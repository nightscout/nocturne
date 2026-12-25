using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Nocturne.API.Services.V4;
using Nocturne.API.Tests.TestDoubles;
using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Contracts.Sleep;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Mappers;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Tests.Shared.Infrastructure;
using Nocturne.Infrastructure.Data.Repositories;

namespace Nocturne.API.Tests.Services.V4;

public class ActivityDecomposerBatchTests : IDisposable
{
    private static readonly DateTimeOffset ReceivedAt = new(2026, 10, 29, 3, 4, 5, 678, TimeSpan.Zero);

    private readonly NocturneDbContext _context;
    private readonly Mock<IStateSpanRepository> _stateSpanRepoMock;
    private readonly Mock<ISleepService> _sleepServiceMock;
    private readonly ActivityDecomposer _decomposer;

    public ActivityDecomposerBatchTests()
    {
        _context = TestDbContextFactory.CreateInMemoryContext();
        _context.TenantId = Guid.Parse("00000000-0000-0000-0000-000000000001");

        _stateSpanRepoMock = new Mock<IStateSpanRepository>();
        _stateSpanRepoMock
            .Setup(x => x.CreateActivitiesAsStateSpansAsync(
                It.IsAny<IEnumerable<StateSpan>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IEnumerable<StateSpan> spans, WriteOrigin _, CancellationToken _) => [.. spans]);

        _sleepServiceMock = new Mock<ISleepService>();
        _sleepServiceMock
            .Setup(x => x.UpsertSessionAsync(It.IsAny<SleepSession>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((SleepSession session, CancellationToken _) =>
            {
                session.Id = Guid.CreateVersion7().ToString();
                return session;
            });

        _decomposer = ActivityDecomposerDoubles.Build(
            new ActivityRecordRepository(_context.AsFactory(), TimeProvider.System),
            _stateSpanRepoMock.Object,
            _sleepServiceMock.Object, time: new FakeTimeProvider(ReceivedAt));
    }

    public void Dispose()
    {
        _context.Dispose();
        GC.SuppressFinalize(this);
    }

    [Fact]
    public async Task DecomposeBatchAsync_RoutesHeartRateToRepo()
    {
        // Arrange
        var activities = new List<Activity>
        {
            CreateHeartRateActivity("hr1", 72),
            CreateHeartRateActivity("hr2", 85),
        };

        // Act
        var result = await _decomposer.DecomposeBatchAsync(activities, WriteOrigin.Live);

        // Assert - heart rates stored via DbContext
        _context.HeartRates.Should().HaveCount(2);
        result.CreatedRecords.Should().HaveCount(2);
        result.CorrelationId.Should().NotBeNull();

        _stateSpanRepoMock.Verify(
            x => x.CreateActivitiesAsStateSpansAsync(
                It.IsAny<IEnumerable<StateSpan>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task DecomposeBatchAsync_HealthRowsCarryTheConnectorsFingerprintUntilAWriteRestatesThem()
    {
        const string connector = "nightscout-connector";
        const string heartId = "65f1a2b3c4d5e6f7a8b9c0e1";
        const string stepsId = "65f1a2b3c4d5e6f7a8b9c0e2";
        Activity Heart() => WithSource(CreateHeartRateActivity(heartId, 72), connector);
        Activity Steps() => WithSource(CreateStepCountActivity(stepsId, 1500), connector);

        var first = new Dictionary<(string? Source, string LegacyId), string?>
        {
            [(connector, heartId)] = "fp-1",
            [(connector, stepsId)] = "fp-1",
        };
        using (UpstreamFingerprintScope.Open(first))
            await _decomposer.DecomposeBatchAsync([Heart(), Steps()], WriteOrigin.Live);

        (await Fingerprints()).Should().Equal("fp-1", "fp-1");

        var second = new Dictionary<(string? Source, string LegacyId), string?> { [(connector, heartId)] = "fp-2" };
        using (UpstreamFingerprintScope.Open(second))
            await _decomposer.DecomposeBatchAsync([Heart()], WriteOrigin.Live);

        (await Fingerprints()).Should().Equal(["fp-2", "fp-1"], "a write that changes only the fingerprint is still saved");

        await _decomposer.DecomposeBatchAsync([Heart(), Steps()], WriteOrigin.Live);

        (await Fingerprints()).Should().Equal([null, null], "a write with no connector publish under way restates the rows");
        _context.HeartRates.Should().ContainSingle();
        _context.StepCounts.Should().ContainSingle();
    }

    private async Task<List<string?>> Fingerprints() =>
    [
        .. await _context.HeartRates.AsNoTracking().Select(h => h.UpstreamFingerprint).ToListAsync(),
        .. await _context.StepCounts.AsNoTracking().Select(s => s.UpstreamFingerprint).ToListAsync(),
    ];

    private static Activity WithSource(Activity activity, string source)
    {
        activity.DataSource = source;
        return activity;
    }

    [Fact]
    public async Task DecomposeBatchAsync_RoutesStepCountToRepo()
    {
        // Arrange
        var activities = new List<Activity>
        {
            CreateStepCountActivity("sc1", 1500),
        };

        // Act
        var result = await _decomposer.DecomposeBatchAsync(activities, WriteOrigin.Live);

        // Assert - step counts stored via DbContext
        _context.StepCounts.Should().HaveCount(1);
        result.CreatedRecords.Should().HaveCount(1);

        _stateSpanRepoMock.Verify(
            x => x.CreateActivitiesAsStateSpansAsync(
                It.IsAny<IEnumerable<StateSpan>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task DecomposeBatchAsync_XDripUploads_RoutesToSensorTablesAtTimeStamp()
    {
        const long stepsAt = 1_780_000_000_123;
        const long bpmAt = stepsAt + 60_000;
        var activities = System.Text.Json.JsonSerializer.Deserialize<List<Activity>>($$"""
            [
              {"_id":"steps1","type":"steps-total","timeStamp":{{stepsAt}},"created_at":"2026-05-28T20:26:40Z","steps":1000},
              {"_id":"hr1","type":"hr-bpm","timeStamp":{{bpmAt}},"created_at":"2026-05-28T20:27:40Z","bpm":60}
            ]
            """)!;

        await _decomposer.DecomposeBatchAsync(activities, WriteOrigin.Backfill);

        var steps = _context.StepCounts.Should().ContainSingle().Subject;
        steps.Metric.Should().Be(1000);
        steps.Timestamp.Should().Be(DateTimeOffset.FromUnixTimeMilliseconds(stepsAt).UtcDateTime);

        _context.HeartRates.Should().ContainSingle().Which.Timestamp
            .Should().Be(DateTimeOffset.FromUnixTimeMilliseconds(bpmAt).UtcDateTime);

        _stateSpanRepoMock.Verify(
            x => x.CreateActivitiesAsStateSpansAsync(
                It.IsAny<IEnumerable<StateSpan>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task DecomposeBatchAsync_XDripMotionClass_BecomesMotionSpansAtTimeStampWithTheClassAsState()
    {
        const long stillAt = 1_780_000_000_123;
        const long walkingAt = stillAt + 600_000;
        var activities = System.Text.Json.JsonSerializer.Deserialize<List<Activity>>($$"""
            [
              {"type":"motion-class","timeStamp":{{stillAt}},"created_at":"2026-05-28T20:26:40Z","class":"still"},
              {"type":"motion-class","timeStamp":{{walkingAt}},"created_at":"2026-05-28T20:36:40Z","class":"walking"}
            ]
            """)!;
        List<StateSpan>? written = null;
        _stateSpanRepoMock
            .Setup(x => x.CreateActivitiesAsStateSpansAsync(
                It.IsAny<IEnumerable<StateSpan>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .Callback((IEnumerable<StateSpan> spans, WriteOrigin _, CancellationToken _) => written = spans.ToList())
            .ReturnsAsync((IEnumerable<StateSpan> spans, WriteOrigin _, CancellationToken _) => [.. spans]);

        await _decomposer.DecomposeBatchAsync(activities, WriteOrigin.Backfill);

        written.Should().NotBeNull();
        written!.Select(s => (s.Category, s.State, s.StartTimestamp, s.EndTimestamp)).Should().Equal(
            (StateSpanCategory.Motion, "still", DateTimeOffset.FromUnixTimeMilliseconds(stillAt).UtcDateTime, (DateTime?)null),
            (StateSpanCategory.Motion, "walking", DateTimeOffset.FromUnixTimeMilliseconds(walkingAt).UtcDateTime, (DateTime?)null));
    }

    [Fact]
    public async Task DecomposeBatchAsync_RoutesRegularActivityToStateSpans()
    {
        // Arrange
        var activities = new List<Activity>
        {
            CreateRegularActivity("ex1", "exercise"),
        };

        // Act
        var result = await _decomposer.DecomposeBatchAsync(activities, WriteOrigin.Live);

        // Assert
        _stateSpanRepoMock.Verify(
            x => x.CreateActivitiesAsStateSpansAsync(
                It.Is<IEnumerable<StateSpan>>(spans => spans.Count() == 1),
                It.IsAny<WriteOrigin>(),
                It.IsAny<CancellationToken>()),
            Times.Once);

        _context.HeartRates.Should().BeEmpty();
        _context.StepCounts.Should().BeEmpty();
        result.CreatedRecords.Should().HaveCount(1);
    }

    [Fact]
    public async Task DecomposeBatchAsync_EmptyBatch_NoRepositoryCalls()
    {
        // Act
        var result = await _decomposer.DecomposeBatchAsync([], WriteOrigin.Live);

        // Assert
        _context.HeartRates.Should().BeEmpty();
        _context.StepCounts.Should().BeEmpty();
        _stateSpanRepoMock.Verify(
            x => x.CreateActivitiesAsStateSpansAsync(
                It.IsAny<IEnumerable<StateSpan>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()),
            Times.Never);

        result.CreatedRecords.Should().BeEmpty();
        result.CorrelationId.Should().BeNull();
    }

    [Fact]
    public async Task DecomposeBatchAsync_MixedTypes()
    {
        // Arrange - one of each type
        var activities = new List<Activity>
        {
            CreateHeartRateActivity("hr1", 72),
            CreateStepCountActivity("sc1", 3000),
            CreateRegularActivity("ex1", "exercise"),
        };

        // Act
        var result = await _decomposer.DecomposeBatchAsync(activities, WriteOrigin.Live);

        // Assert - correct routing
        _context.HeartRates.Should().HaveCount(1);
        _context.StepCounts.Should().HaveCount(1);

        _stateSpanRepoMock.Verify(
            x => x.CreateActivitiesAsStateSpansAsync(
                It.Is<IEnumerable<StateSpan>>(spans => spans.Count() == 1),
                It.IsAny<WriteOrigin>(),
                It.IsAny<CancellationToken>()),
            Times.Once);

        result.CreatedRecords.Should().HaveCount(3);

        // All records produced in one decompose share a single non-empty correlation id
        result.CorrelationId.Should().NotBeNull().And.NotBe(Guid.Empty);
    }

    [Theory]
    [InlineData("sleep", SleepSessionType.Overnight)]
    [InlineData("nap", SleepSessionType.Nap)]
    public async Task DecomposeBatchAsync_RoutesSleepToTheSleepServiceAsASession(string type, SleepSessionType expected)
    {
        var activity = CreateRegularActivity("sl1", type);
        activity.Duration = 420;

        var result = await _decomposer.DecomposeBatchAsync([activity], WriteOrigin.Backfill);

        _sleepServiceMock.Verify(
            x => x.UpsertSessionAsync(
                It.Is<SleepSession>(s => s.OriginalId == "sl1" && s.Type == expected
                    && s.Source == ActivityRouting.SleepSessionSource),
                It.IsAny<CancellationToken>()),
            Times.Once);
        _stateSpanRepoMock.Verify(
            x => x.CreateActivitiesAsStateSpansAsync(
                It.IsAny<IEnumerable<StateSpan>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()),
            Times.Never);
        var stored = result.CreatedRecords.Should().ContainSingle().Which.Should().BeOfType<Activity>().Subject;
        stored.Type.Should().Be(type);
        stored.Mills.Should().Be(activity.Mills);
        result.Wrote.Should().Equal(true);
    }

    private const string SessionUuid = "0190f3a2-1b2c-7d3e-8f40-5a6b7c8d9e0f";

    /// <summary>
    /// Write-back sends a session no source record names under its uuid, as its <c>identifier</c> and, where
    /// Nightscout keeps it, its <c>_id</c>. Only a pull's copy names the session that way.
    /// </summary>
    [Theory]
    [InlineData(true, "6650f3a2b1c4d5e6f7a8b9c0", SessionUuid, SessionUuid)]
    [InlineData(true, SessionUuid, null, SessionUuid)]
    [InlineData(true, "6650f3a2b1c4d5e6f7a8b9c0", null, null)]
    [InlineData(false, SessionUuid, null, null)]
    [InlineData(false, "6650f3a2b1c4d5e6f7a8b9c0", SessionUuid, null)]
    public async Task APulledSleepCopy_IsWrittenOntoTheSessionItsUuidNames(
        bool pull, string id, string? identifier, string? session)
    {
        var activity = CreateRegularActivity(id, "sleep");
        activity.Duration = 420;
        activity.UpstreamIdentifier = identifier;
        var written = new List<string?>();
        _sleepServiceMock
            .Setup(x => x.UpsertSessionAsync(It.IsAny<SleepSession>(), It.IsAny<CancellationToken>()))
            .Callback((SleepSession s, CancellationToken _) => written.Add(s.Id))
            .ReturnsAsync((SleepSession s, CancellationToken _) => s);

        using (pull ? NightscoutPull.Begin() : null)
            await _decomposer.DecomposeBatchAsync([activity], WriteOrigin.Live);

        written.Should().Equal(session);
    }

    [Fact]
    public async Task DecomposeBatchAsync_SleepTheUserDeleted_IsSkippedAndTheRestOfTheBatchIsStored()
    {
        _sleepServiceMock
            .Setup(x => x.UpsertSessionAsync(It.Is<SleepSession>(s => s.OriginalId == "deleted"), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new RecreationBlockedException("sleep session", "original id 'deleted'"));
        var activities = new List<Activity>
        {
            CreateHeartRateActivity("hr1", 72),
            CreateRegularActivity("deleted", "sleep"),
            CreateRegularActivity("kept", "sleep"),
            CreateRegularActivity("ex1", "exercise"),
        };

        var result = await _decomposer.DecomposeBatchAsync(activities, WriteOrigin.Backfill);

        result.IsDeletedByUser(1).Should().BeTrue();
        result.IsDeletedByUser(2).Should().BeFalse();
        result.SkippedDeleted.Should().Be(1);
        result.Wrote.Should().Equal(true, false, true, false);
        result.CreatedRecords.OfType<Activity>().Select(a => a.Type).Should().Equal("sleep", "exercise");
        _context.HeartRates.Should().ContainSingle();
        _stateSpanRepoMock.Verify(
            x => x.CreateActivitiesAsStateSpansAsync(
                It.Is<IEnumerable<StateSpan>>(spans => spans.Count() == 1), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()),
            Times.Once);
    }

    #region NormalizeMills

    /// <summary>
    /// One case per rung of mills, timestamp, timeStamp, created_at. Each input also carries every
    /// lower rung with a different time, so a case cannot pass by falling through.
    /// </summary>
    [Theory]
    [InlineData(
        """{"mills":1780000000001,"timestamp":1780000000002,"timeStamp":1780000000003,"created_at":"2026-05-28T20:26:44Z"}""",
        1_780_000_000_001, null)]
    [InlineData(
        """{"timestamp":1780000000002,"timeStamp":1780000000003,"created_at":"2026-05-28T20:26:44Z"}""",
        1_780_000_000_002, 0)]
    [InlineData(
        """{"timeStamp":1780000000003,"created_at":"2026-05-28T20:26:44Z"}""",
        1_780_000_000_003, 0)]
    [InlineData(
        """{"timeStamp":"1780000000003","created_at":"2026-05-28T20:26:44Z"}""",
        1_780_000_000_003, 0)]
    [InlineData(
        """{"created_at":"2026-05-28T20:26:44Z"}""",
        1_780_000_004_000, null)]
    [InlineData(
        """{"mills":0,"timestamp":0,"timeStamp":1780000000003,"created_at":"2026-05-28T20:26:44Z"}""",
        1_780_000_000_003, 0)]
    [InlineData(
        """{"timestamp":-1,"timeStamp":"soon","created_at":"2026-05-28T20:26:44Z"}""",
        1_780_000_004_000, null)]
    public void NormalizeMills_TakesTheFirstUsableRung(string json, long expectedMills, int? expectedUtcOffset)
    {
        var activity = System.Text.Json.JsonSerializer.Deserialize<Activity>(json)!;

        ActivityDecomposer.NormalizeMills(activity, ReceivedAt);

        activity.Mills.Should().Be(expectedMills);
        activity.UtcOffset.Should().Be(expectedUtcOffset);
    }

    [Theory]
    [InlineData("""{}""")]
    [InlineData("""{"timeStamp":null,"created_at":null}""")]
    [InlineData("""{"created_at":"soon"}""")]
    public void NormalizeMills_NoUsableTime_DatesTheActivityByReceipt(string json)
    {
        var activity = System.Text.Json.JsonSerializer.Deserialize<Activity>(json)!;

        ActivityDecomposer.NormalizeMills(activity, ReceivedAt);

        activity.Mills.Should().Be(ReceivedAt.ToUnixTimeMilliseconds());
        activity.UtcOffset.Should().BeNull();
    }

    [Theory]
    [InlineData(WriteOrigin.Live)]
    [InlineData(WriteOrigin.Backfill)]
    public async Task DecomposeBatchAsync_AHeartRateWithoutAnyTimeOutsideAnImport_IsStoredAtReceipt(WriteOrigin origin)
    {
        var activity = System.Text.Json.JsonSerializer.Deserialize<Activity>(
            """{"_id":"hr-no-time","type":"hr-bpm","bpm":64}""")!;

        var result = await _decomposer.DecomposeBatchAsync([activity], origin);

        _context.HeartRates.Should().ContainSingle().Which.Timestamp
            .Should().Be(ReceivedAt.UtcDateTime);
        result.SkippedUndated.Should().Be(0);
    }

    [Fact]
    public async Task DecomposeBatchAsync_AnImportedActivityWithoutAnyTime_IsSkippedAndCounted()
    {
        IEnumerable<StateSpan>? written = null;
        _stateSpanRepoMock
            .Setup(x => x.CreateActivitiesAsStateSpansAsync(
                It.IsAny<IEnumerable<StateSpan>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .Callback((IEnumerable<StateSpan> spans, WriteOrigin _, CancellationToken _) => written = [.. spans])
            .ReturnsAsync((IEnumerable<StateSpan> spans, WriteOrigin _, CancellationToken _) => [.. spans]);
        Activity Read(string json) => System.Text.Json.JsonSerializer.Deserialize<Activity>(json)!;

        using var import = NightscoutImport.Begin();
        var result = await _decomposer.DecomposeBatchAsync(
        [
            Read("""{"_id":"exercise-no-time","type":"Exercise"}"""),
            Read("""{"_id":"hr-no-time","type":"hr-bpm","bpm":64}"""),
            Read("""{"type":"steps-total","steps":1200}"""),
            Read("""{"_id":"sleep-no-time","type":"sleep","duration":420}"""),
            Read("""{"_id":"exercise-dated","type":"Exercise","created_at":"2026-10-01T10:00:00Z"}"""),
        ], WriteOrigin.Backfill);

        result.SkippedUndated.Should().Be(4);
        written.Should().ContainSingle().Which.OriginalId.Should().Be("exercise-dated");
        result.CreatedRecords.Should().ContainSingle();
        _context.HeartRates.Should().BeEmpty();
        _context.StepCounts.Should().BeEmpty();
        _sleepServiceMock.Verify(
            x => x.UpsertSessionAsync(It.IsAny<SleepSession>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData("""{"_id":"a","type":"Exercise","mills":1780000000000}""")]
    [InlineData("""{"_id":"a","type":"Exercise","timestamp":1780000000000}""")]
    [InlineData("""{"_id":"a","type":"Exercise","timeStamp":1780000000000}""")]
    [InlineData("""{"_id":"a","type":"Exercise","created_at":"2026-05-28T20:26:40Z"}""")]
    [InlineData("""{"_id":"a","type":"Exercise","created_at":"Thu May 28 2026 22:26:40 GMT+0200 (Central European Summer Time)"}""")]
    [InlineData("""{"_id":"a","type":"Exercise","created_at":"2026-05-28T22:26:40+02:00[Europe/Berlin]"}""")]
    public async Task DecomposeBatchAsync_AnImportedActivityWithATimeOfItsOwn_IsStoredAtIt(string json)
    {
        var activity = System.Text.Json.JsonSerializer.Deserialize<Activity>(json)!;

        using var import = NightscoutImport.Begin();
        var result = await _decomposer.DecomposeBatchAsync([activity], WriteOrigin.Backfill);

        result.SkippedUndated.Should().Be(0);
        result.CreatedRecords.Should().ContainSingle().Which.Should().BeOfType<Activity>()
            .Which.Mills.Should().Be(1_780_000_000_000);
    }

    [Theory]
    [InlineData("""{"_id":"a","type":"Exercise","created_at":"soon"}""")]
    [InlineData("""{"_id":"a","type":"Exercise","created_at":"1970-01-01T00:00:00Z"}""")]
    public async Task DecomposeBatchAsync_AnImportedActivityWhoseOnlyTimeIsUnusable_IsSkipped(string json)
    {
        var activity = System.Text.Json.JsonSerializer.Deserialize<Activity>(json)!;

        using var import = NightscoutImport.Begin();
        var result = await _decomposer.DecomposeBatchAsync([activity], WriteOrigin.Backfill);

        result.SkippedUndated.Should().Be(1);
        result.CreatedRecords.Should().BeEmpty();
    }

    #endregion

    #region MapToStepCount

    [Fact]
    public void MapToStepCount_NonIntegerJsonNumber_Truncates()
    {
        var activity = System.Text.Json.JsonSerializer.Deserialize<Activity>(
            """{"type":"steps-total","steps":12.0}""")!;

        ActivityDecomposer.MapToStepCount(activity).Metric.Should().Be(12);
    }

    [Fact]
    public void MapToStepCount_XDripStepsWithoutId_FlagsItAndKeysItByTime()
    {
        var activity = CreateXDripStepsActivity();
        activity.Mills = 1_780_000_000_123;

        var stepCount = ActivityDecomposer.MapToStepCount(activity);

        stepCount.Id.Should().BeNull();
        stepCount.Metric.Should().Be(1000);
        stepCount.Source.Should().Be(StepCount.PossibleRunningTotalFlag);
        stepCount.IsPossibleRunningTotal().Should().BeTrue();
        stepCount.DataSource.Should().Be("xdrip");
        stepCount.SyncIdentifier.Should().Be("steps-total:1780000000123");
    }

    [Fact]
    public void MapToStepCount_XDripStepsWithId_FlagsItButKeepsTheIdAsKey()
    {
        var activity = CreateXDripStepsActivity();
        activity.Id = "steps1";
        activity.Mills = 1_780_000_000_123;

        var stepCount = ActivityDecomposer.MapToStepCount(activity);

        stepCount.Id.Should().Be("steps1");
        stepCount.Source.Should().Be(StepCount.PossibleRunningTotalFlag);
        stepCount.DataSource.Should().BeNull();
        stepCount.SyncIdentifier.Should().BeNull();
    }

    [Fact]
    public void MapToStepCount_XDripStepsFromAConnector_KeepsTheConnectorSource()
    {
        var activity = CreateXDripStepsActivity();
        activity.Mills = 1_780_000_000_123;
        activity.DataSource = "nightscout-connector";

        var stepCount = ActivityDecomposer.MapToStepCount(activity);

        stepCount.DataSource.Should().Be("nightscout-connector");
        stepCount.SyncIdentifier.Should().Be("steps-total:1780000000123");
    }

    [Fact]
    public void MapToStepCount_XDripStepsWithoutAnyTime_GetsNoKey()
    {
        var stepCount = ActivityDecomposer.MapToStepCount(CreateXDripStepsActivity());

        stepCount.Source.Should().Be(StepCount.PossibleRunningTotalFlag);
        stepCount.DataSource.Should().BeNull();
        stepCount.SyncIdentifier.Should().BeNull();
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public void MapToStepCount_MetricRecord_KeepsItsSourceAndGetsNoKey(int source)
    {
        var activity = CreateStepCountActivity("sc", 1500);
        activity.Id = null;
        activity.AdditionalProperties!["source"] = source;

        var stepCount = ActivityDecomposer.MapToStepCount(activity);

        stepCount.Metric.Should().Be(1500);
        stepCount.Source.Should().Be(source);
        stepCount.IsPossibleRunningTotal().Should().BeFalse();
        stepCount.DataSource.Should().BeNull();
        stepCount.SyncIdentifier.Should().BeNull();
    }

    #endregion

    #region Resent xDrip steps

    [Fact]
    public async Task DecomposeBatchAsync_XDripStepsResentWithoutId_UpdatesTheStoredRow()
    {
        const long at = 1_780_000_000_123;
        const long nextAt = at + 300_000;

        await _decomposer.DecomposeBatchAsync([CreateXDripUpload(at, 400)], WriteOrigin.Live);
        var resent = await _decomposer.DecomposeBatchAsync([CreateXDripUpload(at, 650)], WriteOrigin.Live);
        await _decomposer.DecomposeBatchAsync([CreateXDripUpload(nextAt, 90)], WriteOrigin.Live);

        resent.CreatedRecords.Should().BeEmpty();
        resent.UpdatedRecords.Should().ContainSingle().Which.As<StepCount>().Metric.Should().Be(650);
        _context.StepCounts.OrderBy(s => s.Timestamp)
            .Select(s => new { s.Timestamp, s.Metric, s.Source, s.DataSource, s.SyncIdentifier })
            .Should().Equal(
                new
                {
                    Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(at).UtcDateTime,
                    Metric = 650,
                    Source = StepCount.PossibleRunningTotalFlag,
                    DataSource = (string?)"xdrip",
                    SyncIdentifier = (string?)$"steps-total:{at}",
                },
                new
                {
                    Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(nextAt).UtcDateTime,
                    Metric = 90,
                    Source = StepCount.PossibleRunningTotalFlag,
                    DataSource = (string?)"xdrip",
                    SyncIdentifier = (string?)$"steps-total:{nextAt}",
                });
    }

    [Fact]
    public async Task DecomposeBatchAsync_XDripStepsWithoutId_UpdatesStoredRowAndKeepsTheLastOfEachTime()
    {
        const long at = 1_780_000_000_123;
        const long nextAt = at + 300_000;
        await _decomposer.DecomposeBatchAsync([CreateXDripUpload(at, 400)], WriteOrigin.Live);

        var result = await _decomposer.DecomposeBatchAsync(
            [CreateXDripUpload(at, 650), CreateXDripUpload(nextAt, 10), CreateXDripUpload(nextAt, 90)],
            WriteOrigin.Live);

        result.UpdatedRecords.Should().ContainSingle().Which.As<StepCount>().Metric.Should().Be(650);
        result.CreatedRecords.Should().ContainSingle().Which.As<StepCount>().Metric.Should().Be(90);
        _context.StepCounts.OrderBy(s => s.Timestamp)
            .Select(s => new { s.SyncIdentifier, s.Metric })
            .Should().Equal(
                new { SyncIdentifier = (string?)$"steps-total:{at}", Metric = 650 },
                new { SyncIdentifier = (string?)$"steps-total:{nextAt}", Metric = 90 });
    }

    #endregion

    #region Resent xDrip heart rates

    [Fact]
    public void MapToHeartRate_XDripHeartRateWithoutId_KeysItByTimeAndKeepsItsType()
    {
        var activity = CreateXDripHeartRateUpload(1_780_000_000_123, 72);
        ActivityDecomposer.NormalizeMills(activity, ReceivedAt);

        var heartRate = ActivityDecomposer.MapToHeartRate(activity);

        heartRate.Id.Should().BeNull();
        heartRate.Type.Should().Be("hr-bpm");
        heartRate.Bpm.Should().Be(72);
        heartRate.DataSource.Should().Be("xdrip");
        heartRate.SyncIdentifier.Should().Be("hr-bpm:1780000000123");
    }

    [Fact]
    public void MapToHeartRate_XDripHeartRateWithId_KeepsTheIdAsKey()
    {
        var activity = CreateXDripHeartRateUpload(1_780_000_000_123, 72);
        activity.Id = "hr1";

        var heartRate = ActivityDecomposer.MapToHeartRate(activity);

        heartRate.Id.Should().Be("hr1");
        heartRate.DataSource.Should().BeNull();
        heartRate.SyncIdentifier.Should().BeNull();
    }

    [Fact]
    public void MapToHeartRate_XDripHeartRateFromAConnector_KeepsTheConnectorSource()
    {
        var activity = CreateXDripHeartRateUpload(1_780_000_000_123, 72);
        activity.DataSource = "nightscout-connector";
        ActivityDecomposer.NormalizeMills(activity, ReceivedAt);

        var heartRate = ActivityDecomposer.MapToHeartRate(activity);

        heartRate.DataSource.Should().Be("nightscout-connector");
        heartRate.SyncIdentifier.Should().Be("hr-bpm:1780000000123");
    }

    [Theory]
    [InlineData(null, 1_780_000_000_123)]
    [InlineData("heart", 1_780_000_000_123)]
    [InlineData("hr-bpm", 0)]
    public void MapToHeartRate_NotAnXDripHeartRateOrWithoutTime_GetsNoKey(string? type, long mills)
    {
        var activity = new Activity
        {
            Type = type,
            Mills = mills,
            AdditionalProperties = new Dictionary<string, object> { ["bpm"] = 72 },
        };

        var heartRate = ActivityDecomposer.MapToHeartRate(activity);

        heartRate.Type.Should().Be(type);
        heartRate.DataSource.Should().BeNull();
        heartRate.SyncIdentifier.Should().BeNull();
    }

    [Fact]
    public async Task DecomposeBatchAsync_XDripHeartRateResentWithoutId_StoresEachSampleOnce()
    {
        const long at = 1_780_000_000_123;
        const long nextAt = at + 300_000;

        await _decomposer.DecomposeBatchAsync([CreateXDripHeartRateUpload(at, 70)], WriteOrigin.Live);
        var resent = await _decomposer.DecomposeBatchAsync([CreateXDripHeartRateUpload(at, 70)], WriteOrigin.Live);
        await _decomposer.DecomposeBatchAsync([CreateXDripHeartRateUpload(nextAt, 88)], WriteOrigin.Live);

        resent.CreatedRecords.Should().BeEmpty();
        resent.UpdatedRecords.Should().BeEmpty();
        resent.UnchangedRecords.Should().ContainSingle().Which.As<HeartRate>().Bpm.Should().Be(70);
        _context.HeartRates.OrderBy(h => h.Timestamp)
            .Select(h => new { h.Timestamp, h.Bpm, h.Type, h.DataSource, h.SyncIdentifier })
            .Should().Equal(
                new
                {
                    Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(at).UtcDateTime,
                    Bpm = 70,
                    Type = (string?)"hr-bpm",
                    DataSource = (string?)"xdrip",
                    SyncIdentifier = (string?)$"hr-bpm:{at}",
                },
                new
                {
                    Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(nextAt).UtcDateTime,
                    Bpm = 88,
                    Type = (string?)"hr-bpm",
                    DataSource = (string?)"xdrip",
                    SyncIdentifier = (string?)$"hr-bpm:{nextAt}",
                });
    }

    [Fact]
    public async Task DecomposeBatchAsync_XDripHeartRateResentWithoutId_UpdatesStoredRowAndKeepsTheLastOfEachTime()
    {
        const long at = 1_780_000_000_123;
        const long nextAt = at + 300_000;
        await _decomposer.DecomposeBatchAsync([CreateXDripHeartRateUpload(at, 70)], WriteOrigin.Live);

        var result = await _decomposer.DecomposeBatchAsync(
            [CreateXDripHeartRateUpload(at, 71), CreateXDripHeartRateUpload(nextAt, 80), CreateXDripHeartRateUpload(nextAt, 88)],
            WriteOrigin.Live);

        result.UpdatedRecords.Should().ContainSingle().Which.As<HeartRate>().Bpm.Should().Be(71);
        result.CreatedRecords.Should().ContainSingle().Which.As<HeartRate>().Bpm.Should().Be(88);
        _context.HeartRates.OrderBy(h => h.Timestamp)
            .Select(h => new { h.SyncIdentifier, h.Bpm })
            .Should().Equal(
                new { SyncIdentifier = (string?)$"hr-bpm:{at}", Bpm = 71 },
                new { SyncIdentifier = (string?)$"hr-bpm:{nextAt}", Bpm = 88 });
    }

    #endregion

    #region Reverse mapping

    [Fact]
    public void HeartRateToActivity_CarriesTheUploadedType()
    {
        var activity = ActivityDecomposer.HeartRateToActivity(new HeartRate { Type = "hr-bpm", Bpm = 72 });

        activity.Type.Should().Be("hr-bpm");
        activity.AdditionalProperties!["bpm"].Should().Be(72);
    }

    [Fact]
    public void StepCountToActivity_CarriesTheUploadedType()
    {
        var stepCount = ActivityDecomposer.MapToStepCount(CreateXDripUpload(1_780_000_000_123, 400));

        var activity = ActivityDecomposer.StepCountToActivity(stepCount);

        activity.Type.Should().Be("steps-total");
        activity.AdditionalProperties!["metric"].Should().Be(400);
    }

    #endregion

    #region Classify

    [Theory]
    [InlineData("steps-total", ActivityDestination.StepCount)]
    [InlineData("walk", ActivityDestination.StateSpan)]
    [InlineData(null, ActivityDestination.StateSpan)]
    public void Classify_StepsKey_IsAStepCountOnlyForStepsTotalType(string? type, ActivityDestination expected)
    {
        var activity = new Activity
        {
            Type = type,
            AdditionalProperties = new Dictionary<string, object> { ["steps"] = 1000 },
        };

        _decomposer.Classify(activity).Should().Be(expected);
    }

    [Theory]
    [InlineData(new[] { "bpm" }, "exercise", ActivityDestination.HeartRate)]
    [InlineData(new[] { "metric" }, "exercise", ActivityDestination.StepCount)]
    [InlineData(new[] { "bpm", "metric" }, "steps-total", ActivityDestination.HeartRate)]
    [InlineData(new[] { "bpm" }, "sleep", ActivityDestination.HeartRate)]
    [InlineData(new[] { "metric" }, "nap", ActivityDestination.StepCount)]
    [InlineData(new string[0], "sleep", ActivityDestination.SleepSession)]
    [InlineData(new string[0], "exercise", ActivityDestination.StateSpan)]
    public void Classify_SensorKeysOutrankTheType(string[] keys, string type, ActivityDestination expected)
    {
        var activity = new Activity
        {
            Type = type,
            AdditionalProperties = keys.ToDictionary(k => k, object (_) => 60),
        };

        _decomposer.Classify(activity).Should().Be(expected);
    }

    #endregion

    #region RequiredWriteScope

    [Fact]
    public void RequiredWriteScope_HeartRate_ReturnsHeartRateReadWrite()
    {
        _decomposer.RequiredWriteScope(CreateHeartRateActivity("hr", 72))
            .Should().Be(Scope.HeartRateReadWrite);
    }

    [Fact]
    public void RequiredWriteScope_StepCount_ReturnsStepCountReadWrite()
    {
        _decomposer.RequiredWriteScope(CreateStepCountActivity("sc", 1500))
            .Should().Be(Scope.StepCountReadWrite);
    }

    [Fact]
    public void RequiredWriteScope_XDripStepsTotal_ReturnsStepCountReadWrite()
    {
        _decomposer.RequiredWriteScope(CreateXDripStepsActivity())
            .Should().Be(Scope.StepCountReadWrite);
    }

    [Theory]
    [InlineData("sleep")]
    [InlineData("nap")]
    [InlineData("Sleep")]
    public void RequiredWriteScope_SleepType_ReturnsSleepReadWrite(string type)
    {
        _decomposer.RequiredWriteScope(CreateRegularActivity("s", type))
            .Should().Be(Scope.SleepReadWrite);
    }

    [Theory]
    [InlineData("exercise")]
    [InlineData("running")]
    [InlineData("illness")]
    [InlineData("travel")]
    [InlineData("restaurant")] // contains "rest" but is not an exact sleep type
    public void RequiredWriteScope_RegularActivity_ReturnsTreatmentsReadWrite(string type)
    {
        _decomposer.RequiredWriteScope(CreateRegularActivity("r", type))
            .Should().Be(Scope.TreatmentsReadWrite);
    }

    #endregion

    #region RequiredReadScope

    [Fact]
    public void RequiredReadScope_HeartRate_ReturnsHeartRateRead()
    {
        _decomposer.RequiredReadScope(CreateHeartRateActivity("hr", 72))
            .Should().Be(Scope.HeartRateRead);
    }

    [Fact]
    public void RequiredReadScope_StepCount_ReturnsStepCountRead()
    {
        _decomposer.RequiredReadScope(CreateStepCountActivity("sc", 1500))
            .Should().Be(Scope.StepCountRead);
    }

    [Fact]
    public void RequiredReadScope_XDripStepsTotal_ReturnsStepCountRead()
    {
        _decomposer.RequiredReadScope(CreateXDripStepsActivity())
            .Should().Be(Scope.StepCountRead);
    }

    [Theory]
    [InlineData("sleep")]
    [InlineData("nap")]
    [InlineData("Sleep")]
    public void RequiredReadScope_SleepType_ReturnsSleepRead(string type)
    {
        _decomposer.RequiredReadScope(CreateRegularActivity("s", type))
            .Should().Be(Scope.SleepRead);
    }

    /// <summary>
    /// Regular activities route to StateSpans, which the merged read serves under treatments. Unlike
    /// the write scope this is never null: every record in the merged response needs a category to
    /// be filtered on, so "no category" would mean "visible to anyone admitted".
    /// </summary>
    [Theory]
    [InlineData("exercise")]
    [InlineData("running")]
    [InlineData("illness")]
    [InlineData("travel")]
    [InlineData("restaurant")]
    public void RequiredReadScope_RegularActivity_ReturnsTreatmentsRead(string type)
    {
        _decomposer.RequiredReadScope(CreateRegularActivity("r", type))
            .Should().Be(Scope.TreatmentsRead);
    }

    /// <summary>
    /// The read scope must be the read counterpart of the write scope for the same record, so the
    /// read gate and the write gate cannot classify a record into different categories.
    /// </summary>
    [Fact]
    public void RequiredReadScope_IsTheReadCounterpartOfRequiredWriteScope()
    {
        foreach (var activity in new[]
                 {
                     CreateHeartRateActivity("hr", 72),
                     CreateStepCountActivity("sc", 1500),
                     CreateRegularActivity("s", "sleep"),
                 })
        {
            var writeScope = _decomposer.RequiredWriteScope(activity);
            _decomposer.RequiredReadScope(activity)
                .Should().Be(Scope.ImpliedReadScope(writeScope!));
        }
    }

    #endregion

    /// <summary>
    /// What each activity of a batch wrote, by batch index, as the activity service reads it to
    /// decide what to announce: a new step count heads the batch, so a heart rate's batch index differs
    /// from its place among the heart rates.
    /// </summary>
    [Fact]
    public async Task DecomposeBatchAsync_ReportsWhatEachActivityWroteByBatchIndex()
    {
        await _decomposer.DecomposeBatchAsync(
            [CreateHeartRateActivity("a0000000000000000000000a", 70), CreateHeartRateActivity("a0000000000000000000000b", 70),
             CreateHeartRateActivity("a0000000000000000000000d", 70)],
            WriteOrigin.Live);
        var tombstone = _context.HeartRates.Single(h => h.OriginalId == "a0000000000000000000000d");
        tombstone.DeletedAt = DateTime.UtcNow;
        _context.Entry(tombstone).Property("DeletedByUser").CurrentValue = true;
        await _context.SaveChangesAsync();
        _context.ChangeTracker.Clear();

        var result = await _decomposer.DecomposeBatchAsync(
        [
            CreateStepCountActivity("a0000000000000000000000f", 300),
            CreateHeartRateActivity("a0000000000000000000000a", 70),
            CreateHeartRateActivity("a0000000000000000000000b", 75),
            CreateHeartRateActivity("a0000000000000000000000c", 79),
            CreateHeartRateActivity("a0000000000000000000000c", 80),
            CreateHeartRateActivity("a0000000000000000000000d", 70),
        ], WriteOrigin.Live);

        result.Wrote.Should().Equal(
            [true, false, true, false, true, false],
            "a new or changed record wrote; an unchanged re-send, a superseded duplicate and a user tombstone did not");
        Enumerable.Range(0, 6).Where(result.IsDeletedByUser).Should().Equal([5]);
    }

    #region Helpers

    private static Activity CreateHeartRateActivity(string id, int bpm)
    {
        return new Activity
        {
            Id = id,
            Mills = 1700000000000,
            EnteredBy = "test",
            AdditionalProperties = new Dictionary<string, object>
            {
                ["bpm"] = bpm,
                ["accuracy"] = 1,
            },
        };
    }

    private static Activity CreateStepCountActivity(string id, int metric)
    {
        return new Activity
        {
            Id = id,
            Mills = 1700000000000,
            EnteredBy = "test",
            AdditionalProperties = new Dictionary<string, object>
            {
                ["metric"] = metric,
                ["source"] = 1,
            },
        };
    }

    private static Activity CreateXDripStepsActivity() => new()
    {
        Type = "steps-total",
        AdditionalProperties = new Dictionary<string, object> { ["steps"] = 1000 },
    };

    private static Activity CreateXDripUpload(long timeStamp, int steps)
    {
        var createdAt = DateTimeOffset.FromUnixTimeMilliseconds(timeStamp).ToString("yyyy-MM-dd'T'HH:mm:ss'Z'");
        return System.Text.Json.JsonSerializer.Deserialize<Activity>(
            $$"""{"type":"steps-total","timeStamp":{{timeStamp}},"created_at":"{{createdAt}}","steps":{{steps}}}""")!;
    }

    private static Activity CreateXDripHeartRateUpload(long timeStamp, int bpm)
    {
        var createdAt = DateTimeOffset.FromUnixTimeMilliseconds(timeStamp).ToString("yyyy-MM-dd'T'HH:mm:ss'Z'");
        return System.Text.Json.JsonSerializer.Deserialize<Activity>(
            $$"""{"type":"hr-bpm","timeStamp":{{timeStamp}},"created_at":"{{createdAt}}","bpm":{{bpm}}}""")!;
    }

    private static Activity CreateRegularActivity(string id, string type)
    {
        return new Activity
        {
            Id = id,
            Mills = 1700000000000,
            Type = type,
            EnteredBy = "test",
        };
    }

    #endregion
}
