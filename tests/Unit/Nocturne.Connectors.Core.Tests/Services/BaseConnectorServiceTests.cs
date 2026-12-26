using System.Net;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Nocturne.Connectors.Core.Extensions;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.Core.Services;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models.Connectors;
using Nocturne.Core.Models.Services;
using Nocturne.Infrastructure.Outbound;
using Nocturne.Tests.Shared.Connectors;
using Nocturne.Tests.Shared.Logging;
using Xunit;

namespace Nocturne.Connectors.Core.Tests.Services;

public class BaseConnectorServiceTests
{
    public class TestConnectorService : BaseConnectorService<TestConfig>
    {
        public TestConnectorService(
            HttpClient httpClient,
            ILogger<TestConnectorService> logger,
            IConnectorPublisher? publisher = null,
            TimeProvider? timeProvider = null,
            IRetryDelayStrategy? retryDelayStrategy = null)
            : base(httpClient,
                new ConnectorServerResolver<TestConfig>(null, null, null),
                logger, retryDelayStrategy ?? new RecordingRetryDelayStrategy(), timeProvider ?? TimeProvider.System, publisher)
        {
        }

        protected override string ConnectorSource => "test";
        public override string ServiceName => "Test";

        // These tests exercise the base helpers directly, never a sync run.
        protected override Task<SyncResult> PerformSyncInternalAsync(
            SyncRequest request,
            TestConfig config,
            CancellationToken cancellationToken)
            => throw new NotSupportedException();

        // Exposes the protected retry helper so its attempt-count behaviour can be tested directly.
        public Task<string?> InvokeExecuteWithRetryAsync(
            Func<Task<string?>> operation,
            int maxRetries,
            Func<Task<bool>>? reAuthenticateOnUnauthorized = null,
            CancellationToken cancellationToken = default)
            => ExecuteWithRetryAsync(
                operation, reAuthenticateOnUnauthorized, maxRetries, cancellationToken: cancellationToken);

        // Expose the protected per-run publish-origin resolvers so the watermark→origin mapping
        // and the per-run memoization (anti-flood guard) can be asserted directly.
        public Task<WriteOrigin> CallGlucoseOrigin() => GlucosePublishOriginAsync();
        public Task<WriteOrigin> CallTreatmentOrigin() => TreatmentPublishOriginAsync();
        public Task<WriteOrigin> CallDeviceOrigin() => DevicePublishOriginAsync();
        public DateTime CallDefaultInitialSyncFloor() => DefaultInitialSyncFloor();
        public DateTime? CallInitialSyncFloor() => InitialSyncFloor;
    }

    public class TestConfig : BaseConnectorConfiguration;

    [Fact]
    public void DefaultInitialSyncFloor_IsSixMonthsBeforeTheInjectedClock()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 8, 31, 9, 30, 0, TimeSpan.Zero));
        var service = new TestConnectorService(new HttpClient(), NullLogger<TestConnectorService>.Instance, timeProvider: clock);

        service.CallDefaultInitialSyncFloor().Should().Be(new DateTime(2026, 2, 28, 9, 30, 0, DateTimeKind.Utc));
        service.CallInitialSyncFloor().Should().Be(service.CallDefaultInitialSyncFloor());
    }

    [Fact]
    public void DefaultInitialSyncFloor_FollowsTheClockAsItAdvances()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 3, 1, 0, 0, 0, TimeSpan.Zero));
        var service = new TestConnectorService(new HttpClient(), NullLogger<TestConnectorService>.Instance, timeProvider: clock);

        clock.Advance(TimeSpan.FromDays(31));

        service.CallDefaultInitialSyncFloor().Should().Be(new DateTime(2025, 10, 1, 0, 0, 0, DateTimeKind.Utc));
    }

    /// <summary>A connector whose source starts at <paramref name="historyStart"/>, recording the request its run is handed.</summary>
    private sealed class WindowProbe(DateTime? historyStart)
        : BaseConnectorService<TestConfig>(
            new HttpClient(),
            new ConnectorServerResolver<TestConfig>(null, null, null),
            NullLogger<WindowProbe>.Instance,
            new RecordingRetryDelayStrategy(), timeProvider: TimeProvider.System)
    {
        public SyncRequest? Handed { get; private set; }

        protected override string ConnectorSource => "test";
        public override string ServiceName => "Test";
        protected override DateTime? HistoryStart(TestConfig config) => historyStart;

        protected override Task<SyncResult> PerformSyncInternalAsync(
            SyncRequest request, TestConfig config, CancellationToken cancellationToken)
        {
            Handed = request;
            return Task.FromResult(new SyncResult { Success = true });
        }
    }

    private sealed class RefusedRun(ILogger logger, string reason)
        : BaseConnectorService<TestConfig>(
            new HttpClient(),
            new ConnectorServerResolver<TestConfig>(null, null, null),
            new RecordedLogger<RefusedRun>(logger),
            new RecordingRetryDelayStrategy(), timeProvider: TimeProvider.System)
    {
        protected override string ConnectorSource => "test";
        public override string ServiceName => "Test";

        protected override Task<SyncResult> PerformSyncInternalAsync(
            SyncRequest request, TestConfig config, CancellationToken cancellationToken) =>
            throw new OutboundRefusedException(reason, isFinal: true);
    }

    private sealed class RecordedLogger<T>(ILogger inner) : ILogger<T>
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => inner.BeginScope(state);
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) =>
            inner.Log(logLevel, eventId, state, exception, formatter);
    }

    [Fact]
    public async Task SyncDataAsync_AFinalRefusalOutsideAnyRetry_IsRecordedAsTheRefusalNotAnUnexpectedError()
    {
        const string reason = "Nocturne will not send requests to that address.";
        var logger = new Mock<ILogger>();
        logger.Setup(l => l.IsEnabled(It.IsAny<LogLevel>())).Returns(true);
        var run = new RefusedRun(logger.Object, reason);

        var result = await run.SyncDataAsync(new TestConfig(), CancellationToken.None);

        result.Success.Should().BeFalse();
        result.Message.Should().Be(reason);
        result.Errors.Should().ContainSingle().Which.Should().Be(reason);
        logger.Invocations
            .Where(i => i.Method.Name == nameof(ILogger.Log) && i.Arguments[0] is LogLevel.Error && i.Arguments[3] is Exception)
            .Should().BeEmpty("a refusal is recorded by name, not logged as an unexpected error with a stack trace");
    }

    private sealed class ErrorProbe(ILogger logger)
        : BaseConnectorService<TestConfig>(
            new HttpClient(),
            new ConnectorServerResolver<TestConfig>(null, null, null),
            new RecordedLogger<ErrorProbe>(logger),
            new RecordingRetryDelayStrategy(), timeProvider: TimeProvider.System)
    {
        protected override string ConnectorSource => "test";
        public override string ServiceName => "Test";

        protected override Task<SyncResult> PerformSyncInternalAsync(
            SyncRequest request, TestConfig config, CancellationToken cancellationToken) =>
            Task.FromResult(new SyncResult { Success = true });

        public bool Track(Exception ex) => TrackIfRefused(ex, "A lookup");
        public SyncResult? Refused() => RefusedResult();
        public void RecordRun(SyncResult result, Exception ex) => RecordSyncError(result, ex);
        public void RecordType(SyncResult result, Exception ex) => RecordTypeSyncError(result, SyncDataType.Glucose, ex);
    }

    private static string[] Messages(Mock<ILogger> logger) =>
        [.. logger.Invocations
            .Where(i => i.Method.Name == nameof(ILogger.Log))
            .Select(i => LoggedState.Text(i.Arguments[2]))];

    [Fact]
    public void TrackIfRefused_AFinalRefusal_RecordsItByOperationAndSaysSo()
    {
        var logger = new Mock<ILogger>();
        var probe = new ErrorProbe(logger.Object);

        probe.Track(new OutboundRefusedException("not sent", isFinal: true)).Should().BeTrue();

        probe.Refused()!.Errors.Should().ContainSingle().Which.Should().Be("not sent");
        probe.Refused()!.Success.Should().BeFalse();
        probe.Refused()!.Reason.Should().Be(ConnectorSyncReason.RequestRefused);
        Messages(logger).Should().ContainSingle().Which.Should().Contain("A lookup was not sent");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TrackIfRefused_AnythingElse_RecordsNothing(bool aNonFinalRefusal)
    {
        var probe = new ErrorProbe(new Mock<ILogger>().Object);
        Exception ex = aNonFinalRefusal
            ? new OutboundRefusedException("later", isFinal: false)
            : new HttpRequestException("down");

        probe.Track(ex).Should().BeFalse();

        probe.Refused().Should().BeNull();
    }

    private static bool LoggedAnErrorWithTheException(Mock<ILogger> logger) =>
        logger.Invocations.Any(i =>
            i.Method.Name == nameof(ILogger.Log) && i.Arguments[0] is LogLevel.Error && i.Arguments[3] is Exception);

    [Fact]
    public void RecordSyncError_AFailure_AddsASyncErrorAndLogsItWithTheException()
    {
        var logger = new Mock<ILogger>();
        var failed = new SyncResult { Success = true };

        new ErrorProbe(logger.Object).RecordRun(failed, new HttpRequestException("down"));

        failed.Success.Should().BeFalse();
        failed.Errors.Should().ContainSingle().Which.Should().Be("Sync error: down");
        Messages(logger).Should().Contain(m => m.Contains("Sync failed"));
        LoggedAnErrorWithTheException(logger).Should().BeTrue();
    }

    [Fact]
    public void RecordSyncError_AFinalRefusal_OnlyNamesItself()
    {
        var logger = new Mock<ILogger>();
        var probe = new ErrorProbe(logger.Object);
        var refused = new SyncResult { Success = true };

        probe.RecordRun(refused, new OutboundRefusedException("not sent", isFinal: true));

        refused.Success.Should().BeFalse();
        refused.Errors.Should().BeEmpty("the run names the refusal itself");
        probe.Refused()!.Message.Should().Be("not sent");
        Messages(logger).Should().Contain(m => m.Contains("The sync was not sent"));
        LoggedAnErrorWithTheException(logger).Should().BeFalse("a refusal is not logged with a stack trace");
    }

    [Fact]
    public void RecordTypeSyncError_AFailure_AddsATypeErrorAndLogsItWithTheException()
    {
        var logger = new Mock<ILogger>();
        var failed = new SyncResult { Success = true };

        new ErrorProbe(logger.Object).RecordType(failed, new HttpRequestException("down"));

        failed.Success.Should().BeFalse();
        failed.Errors.Should().ContainSingle().Which.Should().Be("Failed to sync Glucose: down");
        LoggedAnErrorWithTheException(logger).Should().BeTrue();
    }

    [Fact]
    public void RecordTypeSyncError_AFinalRefusal_OnlyNamesItself()
    {
        var logger = new Mock<ILogger>();
        var refused = new SyncResult { Success = true };

        new ErrorProbe(logger.Object).RecordType(refused, new OutboundRefusedException("not sent", isFinal: true));

        refused.Success.Should().BeFalse();
        refused.Errors.Should().BeEmpty("the run names the refusal itself");
        Messages(logger).Should().Contain(m => m.Contains("The Glucose sync was not sent"));
        LoggedAnErrorWithTheException(logger).Should().BeFalse("a refusal is not logged with a stack trace");
    }

    private static readonly DateTime SourceStart = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime WindowEnd = new(2026, 8, 1, 0, 0, 0, DateTimeKind.Utc);

    [Theory]
    [MemberData(nameof(NoLowerBound.Shapes), MemberType = typeof(NoLowerBound))]
    public async Task SyncDataAsync_AWindowWithNoLowerBound_ReachesTheConnectorFromItsHistoryStart(string shape)
    {
        var probe = new WindowProbe(SourceStart);

        await probe.SyncDataAsync(NoLowerBound.Request(shape, WindowEnd), new TestConfig(), CancellationToken.None);

        probe.Handed!.From.Should().Be(SourceStart);
        probe.Handed.To.Should().Be(WindowEnd);
    }

    [Theory]
    [MemberData(nameof(NoLowerBound.Shapes), MemberType = typeof(NoLowerBound))]
    public async Task SyncDataAsync_AWindowWithNoLowerBound_StaysOpenForASourceReadFromAnOpenStart(string shape)
    {
        var probe = new WindowProbe(historyStart: null);

        await probe.SyncDataAsync(NoLowerBound.Request(shape, WindowEnd), new TestConfig(), CancellationToken.None);

        probe.Handed!.From.Should().BeNull("an open start is how such a source reads its whole history");
    }

    [Fact]
    public async Task SyncDataAsync_AWindowWithALowerBound_KeepsIt()
    {
        var asked = SourceStart.AddDays(-10);
        var probe = new WindowProbe(SourceStart);

        await probe.SyncDataAsync(
            new SyncRequest { From = asked, To = WindowEnd }, new TestConfig(), CancellationToken.None);

        probe.Handed!.From.Should().Be(asked);
    }

    [Fact]
    public async Task SyncDataAsync_ARequestWithNeitherBound_IsACatchUpAndGetsNoStart()
    {
        var probe = new WindowProbe(SourceStart);

        await probe.SyncDataAsync(new SyncRequest(), new TestConfig(), CancellationToken.None);

        probe.Handed!.From.Should().BeNull();
        probe.Handed.To.Should().BeNull();
        probe.Handed.Resume.Scheduled.Should().BeTrue("an open request runs as the scheduled catch-up");
    }

    [Fact]
    public async Task SyncDataAsync_ARequestWithABound_IsNotACatchUp()
    {
        var probe = new WindowProbe(SourceStart);

        await probe.SyncDataAsync(new SyncRequest { From = SourceStart }, new TestConfig(), CancellationToken.None);
        var fromOnly = probe.Handed!;
        await probe.SyncDataAsync(new SyncRequest { To = WindowEnd }, new TestConfig(), CancellationToken.None);

        fromOnly.Resume.Scheduled.Should().BeFalse();
        probe.Handed!.Resume.Scheduled.Should().BeFalse();
    }

    [ConnectorRegistration(
        "Declared", "declared", "DECLARED", "Declared", "declared-source",
        HistoryReachUnit = HistoryReachUnit.Days, HistoryReachAmount = 3, Manufacturer = null, Relay = false)]
    public class DeclaredReachConfig : BaseConnectorConfiguration;

    private sealed class DeclaredReachProbe(TimeProvider clock)
        : BaseConnectorService<DeclaredReachConfig>(
            new HttpClient(),
            new ConnectorServerResolver<DeclaredReachConfig>(null, null, null),
            NullLogger<DeclaredReachProbe>.Instance,
            new RecordingRetryDelayStrategy(),
            timeProvider: clock)
    {
        public SyncRequest? Handed { get; private set; }

        public override string ServiceName => "Declared";

        protected override Task<SyncResult> PerformSyncInternalAsync(
            SyncRequest request, DeclaredReachConfig config, CancellationToken cancellationToken)
        {
            Handed = request;
            return Task.FromResult(new SyncResult { Success = true });
        }
    }

    [Theory]
    [MemberData(nameof(NoLowerBound.Shapes), MemberType = typeof(NoLowerBound))]
    public async Task SyncDataAsync_AWindowWithNoLowerBound_StartsAtTheReachTheRegistrationDeclares(string shape)
    {
        var now = new DateTimeOffset(WindowEnd, TimeSpan.Zero);
        var probe = new DeclaredReachProbe(new FakeTimeProvider(now));

        await probe.SyncDataAsync(NoLowerBound.Request(shape, WindowEnd), new DeclaredReachConfig(), CancellationToken.None);

        probe.Handed!.From.Should().Be(WindowEnd.AddDays(-3));
    }

    /// <summary>A configuration whose setting reads the source's whole history in place of the declared reach.</summary>
    [ConnectorRegistration(
        "Setting", "setting", "SETTING", "Setting", "setting-source",
        HistoryReachUnit = HistoryReachUnit.Days, HistoryReachAmount = 3, Manufacturer = null, Relay = false)]
    public class SettingReachConfig : BaseConnectorConfiguration
    {
        public bool ReadsWholeHistory { get; set; }

        public override ConnectorHistoryReach HistoryReach() =>
            ReadsWholeHistory ? ConnectorHistoryReach.Whole : base.HistoryReach();
    }

    private sealed class SettingReachProbe(TimeProvider clock)
        : BaseConnectorService<SettingReachConfig>(
            new HttpClient(),
            new ConnectorServerResolver<SettingReachConfig>(null, null, null),
            NullLogger<SettingReachProbe>.Instance,
            new RecordingRetryDelayStrategy(),
            timeProvider: clock)
    {
        public SyncRequest? Handed { get; private set; }

        public override string ServiceName => "Setting";

        protected override Task<SyncResult> PerformSyncInternalAsync(
            SyncRequest request, SettingReachConfig config, CancellationToken cancellationToken)
        {
            Handed = request;
            return Task.FromResult(new SyncResult { Success = true });
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SyncDataAsync_AWindowWithNoLowerBound_StartsAtTheReachTheConfigurationAnswers(bool readsWholeHistory)
    {
        var now = new DateTimeOffset(WindowEnd, TimeSpan.Zero);
        var probe = new SettingReachProbe(new FakeTimeProvider(now));

        await probe.SyncDataAsync(
            new SyncRequest { To = WindowEnd },
            new SettingReachConfig { ReadsWholeHistory = readsWholeHistory },
            CancellationToken.None);

        probe.Handed!.From.Should().Be(readsWholeHistory ? null : WindowEnd.AddDays(-3));
    }

    private static readonly DateTime FirstSyncFloorDate = new(2026, 2, 1, 0, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime FirstSyncHistoryStart = new(2026, 7, 31, 0, 0, 0, DateTimeKind.Utc);

    /// <summary>A connector with the given floor and history start, recording the resume points of its scheduled run.</summary>
    private sealed class FirstSyncProbe(
        DateTime? floor, DateTime? historyStart, IConnectorPublisher? publisher = null, TimeProvider? clock = null)
        : BaseConnectorService<TestConfig>(
            new HttpClient(),
            new ConnectorServerResolver<TestConfig>(null, null, null),
            NullLogger<FirstSyncProbe>.Instance,
            new RecordingRetryDelayStrategy(),
            clock ?? TimeProvider.System,
            publisher)
    {
        public Dictionary<ResumeFamily, DateTime?> Points { get; } = [];

        public DateTime? FirstStart => FirstSyncStart(new TestConfig());
        public DateTime ConcreteStart => ConcreteFirstSyncStart(new TestConfig());

        protected override string ConnectorSource => "test";
        public override string ServiceName => "Test";
        protected override DateTime? InitialSyncFloor => floor;
        protected override DateTime? HistoryStart(TestConfig config) => historyStart;

        protected override IEnumerable<ResumeKey> ResumesFrom(SyncRequest request, TestConfig config) =>
            [ResumeFamily.Glucose, ResumeFamily.Treatments, ResumeFamily.StateSpans,
                ResumeFamily.DeviceStatus, ResumeFamily.Activity];

        protected override Task<SyncResult> PerformSyncInternalAsync(
            SyncRequest request, TestConfig config, CancellationToken cancellationToken)
        {
            foreach (var family in Enum.GetValues<ResumeFamily>())
                Points[family] = request.Resume.Point(family);
            return Task.FromResult(new SyncResult { Success = true });
        }
    }

    public static TheoryData<bool, bool> FloorAndHistoryStartPresence => new()
    {
        { true, true },
        { true, false },
        { false, true },
        { false, false },
    };

    [Theory]
    [MemberData(nameof(FloorAndHistoryStartPresence))]
    public void FirstSyncStart_IsTheLaterOfTheFloorAndTheHistoryStart_AnAbsentOneLeavingTheOther(
        bool hasFloor, bool hasHistoryStart)
    {
        var floor = hasFloor ? FirstSyncFloorDate : (DateTime?)null;
        var historyStart = hasHistoryStart ? FirstSyncHistoryStart : (DateTime?)null;

        var start = new FirstSyncProbe(floor, historyStart).FirstStart;

        start.Should().Be((hasFloor, hasHistoryStart) switch
        {
            (true, true) => FirstSyncHistoryStart,
            (true, false) => FirstSyncFloorDate,
            (false, true) => FirstSyncHistoryStart,
            _ => (DateTime?)null,
        });
    }

    [Fact]
    public void FirstSyncStart_WithTheHistoryStartBeforeTheFloor_KeepsTheFloor()
    {
        new FirstSyncProbe(FirstSyncHistoryStart, FirstSyncFloorDate).FirstStart.Should().Be(FirstSyncHistoryStart);
    }

    [Fact]
    public void ConcreteFirstSyncStart_WithBothBoundsOpen_IsTheDefaultInitialSyncFloor()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 8, 31, 9, 30, 0, TimeSpan.Zero));

        new FirstSyncProbe(null, null, clock: clock).ConcreteStart.Should().Be(
            new DateTime(2026, 2, 28, 9, 30, 0, DateTimeKind.Utc));
    }

    [Fact]
    public void ConcreteFirstSyncStart_WithAHistoryStart_IsFirstSyncStart()
    {
        new FirstSyncProbe(null, FirstSyncHistoryStart).ConcreteStart.Should().Be(FirstSyncHistoryStart);
    }

    [Fact]
    public async Task ScheduledSync_WithNothingStored_StartsEveryFamilyNoEarlierThanTheHistoryStart()
    {
        var publisher = new Mock<IConnectorPublisher>();
        publisher.SetupGet(p => p.IsAvailable).Returns(true);
        publisher.SetupGet(p => p.Glucose).Returns(Mock.Of<IGlucosePublisher>());
        publisher.SetupGet(p => p.Treatments).Returns(Mock.Of<ITreatmentPublisher>());
        publisher.SetupGet(p => p.Device).Returns(Mock.Of<IDevicePublisher>());
        publisher.SetupGet(p => p.Metadata).Returns(Mock.Of<IMetadataPublisher>());
        var probe = new FirstSyncProbe(FirstSyncFloorDate, FirstSyncHistoryStart, publisher.Object);

        await probe.SyncDataAsync(new SyncRequest(), new TestConfig(), CancellationToken.None);

        probe.Points.Should().Contain(new Dictionary<ResumeFamily, DateTime?>
        {
            [ResumeFamily.Glucose] = FirstSyncHistoryStart,
            [ResumeFamily.Treatments] = FirstSyncHistoryStart,
            [ResumeFamily.StateSpans] = FirstSyncHistoryStart,
            [ResumeFamily.DeviceStatus] = FirstSyncHistoryStart,
            [ResumeFamily.Activity] = FirstSyncHistoryStart,
        });
    }

    [Fact]
    public async Task ScheduledSync_WithNoHistoryStart_LeavesDeviceStatusAndActivityOpen()
    {
        var publisher = new Mock<IConnectorPublisher>();
        publisher.SetupGet(p => p.IsAvailable).Returns(true);
        publisher.SetupGet(p => p.Glucose).Returns(Mock.Of<IGlucosePublisher>());
        publisher.SetupGet(p => p.Treatments).Returns(Mock.Of<ITreatmentPublisher>());
        publisher.SetupGet(p => p.Device).Returns(Mock.Of<IDevicePublisher>());
        publisher.SetupGet(p => p.Metadata).Returns(Mock.Of<IMetadataPublisher>());
        var probe = new FirstSyncProbe(FirstSyncFloorDate, null, publisher.Object);

        await probe.SyncDataAsync(new SyncRequest(), new TestConfig(), CancellationToken.None);

        probe.Points[ResumeFamily.Glucose].Should().Be(FirstSyncFloorDate);
        probe.Points[ResumeFamily.DeviceStatus].Should().BeNull();
        probe.Points[ResumeFamily.Activity].Should().BeNull();
    }

    [Fact]
    public async Task ScheduledSync_WithARecordStored_StartsFiveMinutesBelowIt()
    {
        var newest = new DateTime(2026, 12, 1, 12, 0, 0, DateTimeKind.Utc);
        var device = new Mock<IDevicePublisher>();
        device.Setup(d => d.GetLatestDeviceStatusTimestampAsync(It.IsAny<string>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(newest);
        var publisher = new Mock<IConnectorPublisher>();
        publisher.SetupGet(p => p.IsAvailable).Returns(true);
        publisher.SetupGet(p => p.Glucose).Returns(Mock.Of<IGlucosePublisher>());
        publisher.SetupGet(p => p.Treatments).Returns(Mock.Of<ITreatmentPublisher>());
        publisher.SetupGet(p => p.Device).Returns(device.Object);
        publisher.SetupGet(p => p.Metadata).Returns(Mock.Of<IMetadataPublisher>());
        var probe = new FirstSyncProbe(FirstSyncFloorDate, FirstSyncHistoryStart, publisher.Object);

        await probe.SyncDataAsync(new SyncRequest(), new TestConfig(), CancellationToken.None);

        probe.Points[ResumeFamily.DeviceStatus].Should().Be(newest.AddMinutes(-5));
    }

    private sealed class ReachMarkProbe(IConnectorPublisher publisher)
        : BaseConnectorService<TestConfig>(
            new HttpClient(),
            new ConnectorServerResolver<TestConfig>(null, null, null),
            NullLogger<ReachMarkProbe>.Instance,
            new RecordingRetryDelayStrategy(),
            TimeProvider.System,
            publisher)
    {
        protected override string ConnectorSource => "test";
        public override string ServiceName => "Test";

        public Task<bool> HasMarkAsync(string collection) => HasReachMarkAsync(collection, CancellationToken.None);

        protected override Task<SyncResult> PerformSyncInternalAsync(
            SyncRequest request, TestConfig config, CancellationToken cancellationToken) =>
            Task.FromResult(new SyncResult { Success = true });
    }

    [Theory]
    [InlineData("Glucose.Through", true)]
    [InlineData("Glucose", false)]
    [InlineData("Treatments.Through", false)]
    public async Task HasReachMarkAsync_IsTrueOnlyForAFamilyWithAReachMark(string stored, bool expected)
    {
        var store = new InMemoryConnectorStateStore();
        store.Resume[stored] = DateTime.UtcNow.AddDays(-1);

        var hasMark = await new ReachMarkProbe(new StoringConnectorPublisher(store)).HasMarkAsync("Glucose");

        hasMark.Should().Be(expected);
    }

    /// <summary>A connector whose run is <paramref name="run"/>, so a test can script what the run does.</summary>
    private sealed class ScriptedConnectorService(
        IConnectorPublisher publisher, Func<SyncResult> run, ILogger<ScriptedConnectorService>? logger = null)
        : BaseConnectorService<TestConfig>(
            new HttpClient(),
            new ConnectorServerResolver<TestConfig>(null, null, null),
            logger ?? NullLogger<ScriptedConnectorService>.Instance,
            new RecordingRetryDelayStrategy(),
            TimeProvider.System,
            publisher)
    {
        protected override string ConnectorSource => "test";
        public override string ServiceName => "Test";

        protected override Task<SyncResult> PerformSyncInternalAsync(
            SyncRequest request, TestConfig config, CancellationToken cancellationToken)
            => Task.FromResult(run());
    }

    /// <summary>
    /// A user who deleted records and re-syncs them gets nothing back. The run has to say so rather
    /// than report the fetched count as if every record landed.
    /// </summary>
    [Fact]
    public async Task SyncDataAsync_ReportsWhatThePublisherSkippedDuringTheRun_ApartFromItemsSynced()
    {
        var publisher = new Mock<IConnectorPublisher>();
        publisher.SetupGet(p => p.IsAvailable).Returns(true);
        var skippedSoFar = 3;
        publisher.SetupGet(p => p.SkippedDeleted).Returns(() => skippedSoFar);
        var service = new ScriptedConnectorService(publisher.Object, () =>
        {
            skippedSoFar += 4;
            return new SyncResult { Success = true, ItemsSynced = { [SyncDataType.Glucose] = 10 } };
        });

        var result = await service.SyncDataAsync(new SyncRequest(), new TestConfig(), CancellationToken.None);

        result.ItemsSkipped.Should().Be(4, "only what this run skipped counts, not the scope's earlier runs");
        result.ItemsSynced[SyncDataType.Glucose].Should().Be(10);
    }

    /// <summary>A reading dated in the future is refused by the store, and the run has to say so.</summary>
    [Fact]
    public async Task SyncDataAsync_ReportsWhatTheStoreRefusedDuringTheRun()
    {
        var publisher = new Mock<IConnectorPublisher>();
        publisher.SetupGet(p => p.IsAvailable).Returns(true);
        var refusedSoFar = 2;
        publisher.SetupGet(p => p.Refused).Returns(() => refusedSoFar);
        var service = new ScriptedConnectorService(publisher.Object, () =>
        {
            refusedSoFar += 5;
            return new SyncResult { Success = true };
        });

        var result = await service.SyncDataAsync(new SyncRequest(), new TestConfig(), CancellationToken.None);

        result.ItemsRefused.Should().Be(5, "only what this run was refused counts, not the scope's earlier runs");
    }

    [Theory]
    [InlineData(false, null, ConnectorSyncReason.Failed)]
    [InlineData(false, ConnectorSyncReason.RateLimited, ConnectorSyncReason.RateLimited)]
    [InlineData(true, null, null)]
    public async Task SyncDataAsync_AFailedRunAlwaysHasAReason(
        bool success, ConnectorSyncReason? given, ConnectorSyncReason? expected)
    {
        var service = new ScriptedConnectorService(
            Mock.Of<IConnectorPublisher>(p => p.IsAvailable), () => new SyncResult { Success = success, Reason = given });

        var result = await service.SyncDataAsync(new SyncRequest(), new TestConfig(), CancellationToken.None);

        result.Reason.Should().Be(expected);
    }

    [Fact]
    public async Task SyncDataAsync_ReportsWhatARowOfAnotherSourceHeldDuringTheRun()
    {
        var publisher = new Mock<IConnectorPublisher>();
        publisher.SetupGet(p => p.IsAvailable).Returns(true);
        var heldSoFar = 2;
        publisher.SetupGet(p => p.HeldByAnotherSource).Returns(() => heldSoFar);
        var service = new ScriptedConnectorService(publisher.Object, () =>
        {
            heldSoFar += 3;
            return new SyncResult { Success = true };
        });

        var result = await service.SyncDataAsync(new SyncRequest(), new TestConfig(), CancellationToken.None);

        result.ItemsHeldByAnotherSource.Should().Be(3, "only what this run was refused counts, not the scope's earlier runs");
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(3, 1)]
    public async Task SyncDataAsync_LogsARunThatARowOfAnotherSourceHeldRecordsOf(int held, int warnings)
    {
        var publisher = new Mock<IConnectorPublisher>();
        publisher.SetupGet(p => p.IsAvailable).Returns(true);
        var heldSoFar = 2;
        publisher.SetupGet(p => p.HeldByAnotherSource).Returns(() => heldSoFar);
        var log = new WarningLog();
        var service = new ScriptedConnectorService(publisher.Object, () =>
        {
            heldSoFar += held;
            return new SyncResult { Success = true };
        }, log);

        await service.SyncDataAsync(new SyncRequest(), new TestConfig(), CancellationToken.None);

        log.Messages.Should().HaveCount(warnings);
        log.Messages.Should().AllSatisfy(message =>
            message.Should().Be("[test] 3 records were not written: a stored row of another source holds their legacy id"));
    }

    private sealed class WarningLog : ILogger<ScriptedConnectorService>
    {
        public List<string> Messages { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Warning && formatter(state, exception).Contains("not written"))
                Messages.Add(formatter(state, exception));
        }
    }

    [Fact]
    public void Constructor_WithHttpClient_ShouldNotOwnHttpClient()
    {
        // Arrange
        var httpClient = new HttpClient();
        var logger = Mock.Of<ILogger<TestConnectorService>>();

        // Act
        var service = new TestConnectorService(httpClient, logger);

        // Assert - HttpClient should not be disposed when service is disposed
        service.Dispose();

        // This will throw if HttpClient was disposed
        _ = httpClient.BaseAddress;
    }

    [Fact]
    public void Constructor_WithNullHttpClient_ShouldThrowArgumentNullException()
    {
        // Arrange
        var logger = Mock.Of<ILogger<TestConnectorService>>();

        // Act & Assert
        Assert.Throws<ArgumentNullException>(() =>
            new TestConnectorService(null!, logger));
    }

    [Fact]
    public void Constructor_WithNullLogger_ShouldThrowArgumentNullException()
    {
        // Arrange
        var httpClient = new HttpClient();

        // Act & Assert
        Assert.Throws<ArgumentNullException>(() =>
            new TestConnectorService(httpClient, null!));
    }

    [Fact]
    public async Task ExecuteWithRetryAsync_RetryableError_AttemptsUpToMaxRetries()
    {
        // Arrange: a connector configured to attempt 5 times, hitting a retryable 503 every time
        var delays = new RecordingRetryDelayStrategy();
        var service = new TestConnectorService(
            new HttpClient(), Mock.Of<ILogger<TestConnectorService>>(), retryDelayStrategy: delays);
        var attempts = 0;
        Func<Task<string?>> alwaysFails = () =>
        {
            attempts++;
            throw new HttpRequestException("unavailable", null, HttpStatusCode.ServiceUnavailable);
        };

        // Act: the helper exhausts every attempt then surfaces the last error
        var act = async () =>
            await service.InvokeExecuteWithRetryAsync(alwaysFails, maxRetries: 5);

        // Assert
        await act.Should().ThrowAsync<HttpRequestException>();
        attempts.Should().Be(5, "maxRetries should drive the number of attempts");
        delays.DelayedAttempts.Should().Equal([0, 1, 2, 3], "five attempts leave four gaps to delay in");
    }

    [Fact]
    public async Task ExecuteWithRetryAsync_ZeroMaxRetries_AttemptsExactlyOnce()
    {
        // Arrange: MaxRetryAttempts of 0 must still try once (clamped to a floor of 1),
        // not skip the operation entirely
        var delays = new RecordingRetryDelayStrategy();
        var service = new TestConnectorService(
            new HttpClient(), Mock.Of<ILogger<TestConnectorService>>(), retryDelayStrategy: delays);
        var attempts = 0;
        Func<Task<string?>> alwaysFails = () =>
        {
            attempts++;
            throw new HttpRequestException("unavailable", null, HttpStatusCode.ServiceUnavailable);
        };

        // Act
        var act = async () =>
            await service.InvokeExecuteWithRetryAsync(alwaysFails, maxRetries: 0);

        // Assert
        await act.Should().ThrowAsync<HttpRequestException>();
        attempts.Should().Be(1, "0 is clamped to a single attempt");
        delays.DelayedAttempts.Should().BeEmpty("a single attempt has nothing to wait between");
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, 0)]
    [InlineData(HttpStatusCode.Unauthorized, 1)]
    [InlineData(HttpStatusCode.Unauthorized, 3)]
    [InlineData(HttpStatusCode.Forbidden, 0)]
    [InlineData(HttpStatusCode.Forbidden, 1)]
    [InlineData(HttpStatusCode.Forbidden, 3)]
    public async Task ExecuteWithRetryAsync_SessionRefusedOnTheLastAttempt_AsksOnceWithTheNewSession(
        HttpStatusCode refusal, int maxRetries)
    {
        var service = new ForbiddenRefusesSessionService(new RecordingRetryDelayStrategy());
        var lastAttempt = Math.Max(1, maxRetries);
        var attempts = 0;
        var signIns = 0;

        var result = await service.InvokeExecuteWithRetryAsync(
            () => ++attempts < lastAttempt
                ? throw new HttpRequestException("fault", null, HttpStatusCode.InternalServerError)
                : signIns == 0
                    ? throw new HttpRequestException("refused", null, refusal)
                    : Task.FromResult<string?>("data"),
            maxRetries,
            () =>
            {
                signIns++;
                return Task.FromResult(true);
            });

        result.Should().Be("data");
        attempts.Should().Be(lastAttempt + 1);
        signIns.Should().Be(1);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.Forbidden, HttpStatusCode.Forbidden)]
    public async Task ExecuteWithRetryAsync_ARefusalOfTheNewSession_ThrowsAccessRefusedWithoutAnotherSignIn(
        HttpStatusCode first, HttpStatusCode second)
    {
        var delays = new RecordingRetryDelayStrategy();
        var service = new ForbiddenRefusesSessionService(delays);
        var attempts = 0;
        var signIns = 0;

        var act = () => service.InvokeExecuteWithRetryAsync(
            () => throw new HttpRequestException("refused", null, ++attempts == 1 ? first : second),
            maxRetries: 5,
            () =>
            {
                signIns++;
                return Task.FromResult(true);
            });

        var thrown = await act.Should().ThrowAsync<SourceRefusedAccessException>();
        thrown.Which.StatusCode.Should().Be(second);
        thrown.Which.Message.Should().Be("Test accepted the sign-in but refused access to the data.");
        attempts.Should().Be(2);
        signIns.Should().Be(1, "a refusal of the session just signed in for is not about the session");
        delays.DelayedAttempts.Should().BeEmpty("a new session replaces the wait");
    }

    /// <summary>A caller that goes on without the fetch, as Eversense does without its history, gets no exception.</summary>
    [Theory]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.Forbidden)]
    public async Task ExecuteWithRetryAsync_ANewSessionAnsweredWith401_EndsAsRefusedAccessWithoutAnotherSignIn(
        HttpStatusCode first)
    {
        var service = new ForbiddenRefusesSessionService(new RecordingRetryDelayStrategy());
        var attempts = 0;
        var signIns = 0;

        var result = await service.InvokeExecuteWithRetryAsync(
            () => throw new HttpRequestException(
                "refused", null, ++attempts == 1 ? first : HttpStatusCode.Unauthorized),
            maxRetries: 5,
            () =>
            {
                signIns++;
                return Task.FromResult(true);
            });

        result.Should().BeNull();
        service.Failure.Should().Be(ConnectorSyncReason.AccessRefused);
        attempts.Should().Be(2);
        signIns.Should().Be(1);
    }

    [Fact]
    public async Task ExecuteWithRetryAsync_UnauthorizedWithFailedReauth_StopsWithoutSpendingAnotherAttempt()
    {
        // Arrange: re-authentication fails, so retrying the same rejected credentials is pointless
        var delays = new RecordingRetryDelayStrategy();
        var service = new TestConnectorService(
            new HttpClient(), Mock.Of<ILogger<TestConnectorService>>(), retryDelayStrategy: delays);
        var attempts = 0;

        Func<Task<string?>> alwaysUnauthorized = () =>
        {
            attempts++;
            throw new HttpRequestException("unauthorized", null, HttpStatusCode.Unauthorized);
        };

        // Act
        var result = await service.InvokeExecuteWithRetryAsync(
            alwaysUnauthorized, maxRetries: 3, () => Task.FromResult(false));

        // Assert
        result.Should().BeNull();
        attempts.Should().Be(1, "there is nothing to retry with once re-authentication fails");
        delays.DelayedAttempts.Should().BeEmpty();
    }

    /// <summary>A source that answers a session it no longer honours with 403.</summary>
    public sealed class ForbiddenRefusesSessionService(IRetryDelayStrategy delays)
        : TestConnectorService(new HttpClient(), NullLogger<TestConnectorService>.Instance, retryDelayStrategy: delays)
    {
        public ConnectorSyncReason Failure => RequestFailure.Reason;

        protected override bool RefusesSession(HttpRequestException ex) => ex.StatusCode == HttpStatusCode.Forbidden;
    }

    [Fact]
    public async Task ExecuteWithRetryAsync_DeclaredSessionRefusal_SignsInOnceAndRetries()
    {
        var delays = new RecordingRetryDelayStrategy();
        var service = new ForbiddenRefusesSessionService(delays);
        var attempts = 0;
        var reAuthentications = 0;

        var result = await service.InvokeExecuteWithRetryAsync(
            () => ++attempts == 1
                ? throw new HttpRequestException("forbidden", null, HttpStatusCode.Forbidden)
                : Task.FromResult<string?>("data"),
            maxRetries: 3,
            () =>
            {
                reAuthentications++;
                return Task.FromResult(true);
            });

        result.Should().Be("data");
        attempts.Should().Be(2);
        reAuthentications.Should().Be(1);
        delays.DelayedAttempts.Should().BeEmpty();
    }

    [Fact]
    public async Task ExecuteWithRetryAsync_DeclaredSessionRefusalWithFailedSignIn_EndsWithoutAnotherAttempt()
    {
        var service = new ForbiddenRefusesSessionService(new RecordingRetryDelayStrategy());
        var attempts = 0;

        var result = await service.InvokeExecuteWithRetryAsync(
            () =>
            {
                attempts++;
                throw new HttpRequestException("forbidden", null, HttpStatusCode.Forbidden);
            },
            maxRetries: 3,
            () => Task.FromResult(false));

        result.Should().BeNull();
        attempts.Should().Be(1);
    }

    [Fact]
    public async Task ExecuteWithRetryAsync_AForbiddenNotDeclaredASessionRefusal_IsNotRetried()
    {
        var service = new TestConnectorService(new HttpClient(), NullLogger<TestConnectorService>.Instance);
        var attempts = 0;
        var reAuthentications = 0;

        var result = await service.InvokeExecuteWithRetryAsync(
            () =>
            {
                attempts++;
                throw new HttpRequestException("forbidden", null, HttpStatusCode.Forbidden);
            },
            maxRetries: 3,
            () =>
            {
                reAuthentications++;
                return Task.FromResult(true);
            });

        result.Should().BeNull();
        attempts.Should().Be(1);
        reAuthentications.Should().Be(0);
    }

    [Fact]
    public async Task ExecuteWithRetryAsync_TimeoutOnALiveToken_IsRetriedAndCanSucceed()
    {
        var delays = new RecordingRetryDelayStrategy();
        var service = new TestConnectorService(
            new HttpClient(), Mock.Of<ILogger<TestConnectorService>>(), retryDelayStrategy: delays);
        var attempts = 0;
        Func<Task<string?>> timesOutOnce = () =>
        {
            attempts++;
            if (attempts == 1)
                throw new TaskCanceledException("HttpClient.Timeout");
            return Task.FromResult<string?>("ok");
        };

        var result = await service.InvokeExecuteWithRetryAsync(timesOutOnce, maxRetries: 3);

        result.Should().Be("ok");
        attempts.Should().Be(2);
        delays.DelayedAttempts.Should().Equal([0], "the timeout waits out the same backoff as any transient failure");
    }

    [Fact]
    public async Task ExecuteWithRetryAsync_TimeoutOnEveryAttempt_EndsLikeAnyExhaustedTransientFailure()
    {
        var delays = new RecordingRetryDelayStrategy();
        var service = new TestConnectorService(
            new HttpClient(), Mock.Of<ILogger<TestConnectorService>>(), retryDelayStrategy: delays);
        var attempts = 0;
        Func<Task<string?>> alwaysTimesOut = () =>
        {
            attempts++;
            throw new TaskCanceledException("HttpClient.Timeout");
        };
        using var live = new CancellationTokenSource();

        var act = async () =>
            await service.InvokeExecuteWithRetryAsync(alwaysTimesOut, maxRetries: 4, cancellationToken: live.Token);

        var thrown = await act.Should().ThrowAsync<TaskCanceledException>();
        thrown.Which.Message.Should().Be("HttpClient.Timeout");
        attempts.Should().Be(4);
        delays.DelayedAttempts.Should().Equal([0, 1, 2]);
        live.IsCancellationRequested.Should().BeFalse();
    }

    [Fact]
    public async Task ExecuteWithRetryAsync_CancelledToken_StopsAtOnceWithoutRetrying()
    {
        var delays = new RecordingRetryDelayStrategy();
        var service = new TestConnectorService(
            new HttpClient(), Mock.Of<ILogger<TestConnectorService>>(), retryDelayStrategy: delays);
        using var cts = new CancellationTokenSource();
        var attempts = 0;
        Func<Task<string?>> cancelsMidRequest = () =>
        {
            attempts++;
            cts.Cancel();
            throw new TaskCanceledException("cancelled", null, cts.Token);
        };

        var act = async () =>
            await service.InvokeExecuteWithRetryAsync(cancelsMidRequest, maxRetries: 5, cancellationToken: cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
        attempts.Should().Be(1);
        delays.DelayedAttempts.Should().BeEmpty();
    }

    private static (TestConnectorService service, Mock<IConnectorPublisher> publisher,
        Mock<IGlucosePublisher> glucose, Mock<ITreatmentPublisher> treatments,
        Mock<IDevicePublisher> device) BuildServiceWithPublisher(
        bool isAvailable = true)
    {
        var glucose = new Mock<IGlucosePublisher>();
        var treatments = new Mock<ITreatmentPublisher>();
        var device = new Mock<IDevicePublisher>();
        var publisher = new Mock<IConnectorPublisher>();
        publisher.SetupGet(p => p.IsAvailable).Returns(isAvailable);
        publisher.SetupGet(p => p.Glucose).Returns(glucose.Object);
        publisher.SetupGet(p => p.Treatments).Returns(treatments.Object);
        publisher.SetupGet(p => p.Device).Returns(device.Object);

        var service = new TestConnectorService(
            new HttpClient(), Mock.Of<ILogger<TestConnectorService>>(), publisher.Object);
        return (service, publisher, glucose, treatments, device);
    }

    [Fact]
    public async Task GlucosePublishOriginAsync_NoPriorData_ReturnsBackfill()
    {
        // Arrange: null watermark = no prior glucose for this source = first-ever sync
        var (service, _, glucose, _, _) = BuildServiceWithPublisher();
        glucose
            .Setup(g => g.GetLatestEntryTimestampAsync(It.IsAny<string>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((DateTime?)null);

        // Act
        var origin = await service.CallGlucoseOrigin();

        // Assert
        origin.Should().Be(WriteOrigin.Backfill);
    }

    [Fact]
    public async Task GlucosePublishOriginAsync_PriorDataExists_ReturnsLive()
    {
        // Arrange: a non-null watermark means the source already has glucose, so this is a live catch-up
        var (service, _, glucose, _, _) = BuildServiceWithPublisher();
        glucose
            .Setup(g => g.GetLatestEntryTimestampAsync(It.IsAny<string>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(DateTime.UtcNow);

        // Act
        var origin = await service.CallGlucoseOrigin();

        // Assert
        origin.Should().Be(WriteOrigin.Live);
    }

    [Fact]
    public async Task GlucosePublishOriginAsync_CalledTwice_MemoizesAndQueriesWatermarkOnce()
    {
        // Arrange
        var (service, _, glucose, _, _) = BuildServiceWithPublisher();
        glucose
            .Setup(g => g.GetLatestEntryTimestampAsync(It.IsAny<string>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((DateTime?)null);

        // Act: two calls within the same run
        var first = await service.CallGlucoseOrigin();
        var second = await service.CallGlucoseOrigin();

        // Assert: identical result, and the watermark was queried only once (the anti-flood memo)
        first.Should().Be(WriteOrigin.Backfill);
        second.Should().Be(first);
        glucose.Verify(
            g => g.GetLatestEntryTimestampAsync(It.IsAny<string>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task GlucosePublishOriginAsync_PublisherUnavailable_ReturnsLiveWithoutQuerying()
    {
        // Arrange: an unavailable publisher can't publish anyway, so origin defaults to Live and skips the query
        var (service, _, glucose, _, _) = BuildServiceWithPublisher(isAvailable: false);

        // Act
        var origin = await service.CallGlucoseOrigin();

        // Assert
        origin.Should().Be(WriteOrigin.Live);
        glucose.Verify(
            g => g.GetLatestEntryTimestampAsync(It.IsAny<string>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task TreatmentPublishOriginAsync_NoPriorData_ReturnsBackfill()
    {
        // Arrange
        var (service, _, _, treatments, _) = BuildServiceWithPublisher();
        treatments
            .Setup(t => t.GetLatestTreatmentTimestampAsync(It.IsAny<string>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((DateTime?)null);

        // Act
        var origin = await service.CallTreatmentOrigin();

        // Assert
        origin.Should().Be(WriteOrigin.Backfill);
    }

    [Fact]
    public async Task TreatmentPublishOriginAsync_PriorDataExists_ReturnsLive()
    {
        // Arrange
        var (service, _, _, treatments, _) = BuildServiceWithPublisher();
        treatments
            .Setup(t => t.GetLatestTreatmentTimestampAsync(It.IsAny<string>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(DateTime.UtcNow);

        // Act
        var origin = await service.CallTreatmentOrigin();

        // Assert
        origin.Should().Be(WriteOrigin.Live);
    }

    [Fact]
    public async Task TreatmentPublishOriginAsync_CalledTwice_MemoizesAndQueriesWatermarkOnce()
    {
        // Arrange
        var (service, _, _, treatments, _) = BuildServiceWithPublisher();
        treatments
            .Setup(t => t.GetLatestTreatmentTimestampAsync(It.IsAny<string>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((DateTime?)null);

        // Act
        var first = await service.CallTreatmentOrigin();
        var second = await service.CallTreatmentOrigin();

        // Assert: identical result, and the watermark was queried only once (the anti-flood memo)
        first.Should().Be(WriteOrigin.Backfill);
        second.Should().Be(first);
        treatments.Verify(
            t => t.GetLatestTreatmentTimestampAsync(It.IsAny<string>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task DevicePublishOriginAsync_NoPriorData_ReturnsBackfill()
    {
        // Arrange: null watermark = no prior device status for this source = first-ever sync
        var (service, _, _, _, device) = BuildServiceWithPublisher();
        device
            .Setup(d => d.GetLatestDeviceStatusTimestampAsync(It.IsAny<string>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((DateTime?)null);

        // Act
        var origin = await service.CallDeviceOrigin();

        // Assert
        origin.Should().Be(WriteOrigin.Backfill);
    }

    [Fact]
    public async Task DevicePublishOriginAsync_PriorDataExists_ReturnsLive()
    {
        // Arrange: a non-null watermark means the source already has device status, so this is a live catch-up
        var (service, _, _, _, device) = BuildServiceWithPublisher();
        device
            .Setup(d => d.GetLatestDeviceStatusTimestampAsync(It.IsAny<string>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(DateTime.UtcNow);

        // Act
        var origin = await service.CallDeviceOrigin();

        // Assert
        origin.Should().Be(WriteOrigin.Live);
    }

    [Fact]
    public async Task DevicePublishOriginAsync_CalledTwice_MemoizesAndQueriesWatermarkOnce()
    {
        // Arrange
        var (service, _, _, _, device) = BuildServiceWithPublisher();
        device
            .Setup(d => d.GetLatestDeviceStatusTimestampAsync(It.IsAny<string>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((DateTime?)null);

        // Act
        var first = await service.CallDeviceOrigin();
        var second = await service.CallDeviceOrigin();

        // Assert: identical result, and the watermark was queried only once (the anti-flood memo)
        first.Should().Be(WriteOrigin.Backfill);
        second.Should().Be(first);
        device.Verify(
            d => d.GetLatestDeviceStatusTimestampAsync(It.IsAny<string>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()),
            Times.Once);
    }
}
