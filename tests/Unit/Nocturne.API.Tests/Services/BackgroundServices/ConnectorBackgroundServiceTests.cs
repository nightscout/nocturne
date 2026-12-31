using System.Net;
using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Nocturne.API.Services.Connectors;
using Nocturne.API.Tests.Services.Connectors;
using Nocturne.API.Multitenancy;
using Nocturne.API.Services;
using Nocturne.API.Services.Audit;
using Nocturne.API.Services.BackgroundServices;
using Nocturne.API.Services.Jobs;
using Nocturne.Connectors.Core.Extensions;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.Core.Services;
using Nocturne.Connectors.Core.Services.ResponseCapture;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Contracts.Connectors;
using Nocturne.Core.Contracts.Jobs;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models.Configuration;
using Nocturne.Core.Models.Connectors;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Tests.Shared.Connectors;
using Nocturne.Tests.Shared.Infrastructure;
using Nocturne.Tests.Shared.Logging;

namespace Nocturne.API.Tests.Services.BackgroundServices;

/// <summary>
/// One run of a connector poller for one tenant, called as <c>JobScheduler</c> calls it: in a scope
/// opened for the row's tenant.
/// </summary>
public class ConnectorBackgroundServiceTests
{
    // A poller that must stay queued is watched this long; it is part of the assertion, not a hang guard.
    private static readonly TimeSpan StaysQueuedFor = TimeSpan.FromMilliseconds(500);

    private const string JobName = "connector:testconnector";

    /// <summary>On the minute, so <c>Start + phase</c> is a point of the tenant's phase.</summary>
    private static readonly DateTimeOffset Start = new(2026, 10, 1, 8, 0, 0, TimeSpan.Zero);

    /// <summary>
    /// Minimal IConnectorConfiguration implementation for testing. The registration attribute is what
    /// names the connector in logs, health rows and the job name.
    /// </summary>
    [ConnectorRegistration("TestConnector", "test-connector", "TESTCONNECTOR", "TestConnector", Manufacturer = null, Relay = false)]
    private class TestConnectorConfig : BaseConnectorConfiguration;

    /// <summary>
    /// Concrete test subclass that returns a preconfigured SyncResult from PerformSyncAsync.
    /// </summary>
    private class TestConnectorBackgroundService : ConnectorBackgroundService<TestConnectorConfig>
    {
        private readonly Action? _onSync;
        private readonly Action<IServiceProvider>? _onSyncScope;
        private readonly Action? _onSyncCompleted;
        private readonly TimeSpan? _perTenantTimeout;
        private readonly Func<DateTime, DateTime?>? _alignedSync;
        private readonly TimeSpan? _minAlignedSpacing;
        private readonly int _hangFirstNCalls;
        private int _callCount;

        public TestConnectorBackgroundService(
            SyncResult syncResult,
            ILogger logger,
            Action? onSync = null,
            Action<IServiceProvider>? onSyncScope = null,
            TimeSpan? perTenantTimeout = null,
            int hangFirstNCalls = 0,
            Action? onSyncCompleted = null,
            ConnectorSyncBudget? budget = null,
            ConnectorPollerNudge? nudge = null,
            ConnectorSyncMetrics? metrics = null,
            TenantRunGuard? runGuard = null,
            Func<DateTime, DateTime?>? alignedSync = null,
            TimeSpan? minAlignedSpacing = null,
            IJobLedger? ledger = null,
            TimeProvider? timeProvider = null)
            : base(budget ?? new ConnectorSyncBudget(), ledger ?? Mock.Of<IJobLedger>(), logger, timeProvider ?? TimeProvider.System, nudge, metrics, runGuard)
        {
            Result = syncResult;
            _onSync = onSync;
            _onSyncScope = onSyncScope;
            _perTenantTimeout = perTenantTimeout;
            _hangFirstNCalls = hangFirstNCalls;
            _onSyncCompleted = onSyncCompleted;
            _alignedSync = alignedSync;
            _minAlignedSpacing = minAlignedSpacing;
        }

        protected override TimeSpan PerTenantSyncTimeout => _perTenantTimeout ?? base.PerTenantSyncTimeout;

        protected override TimeSpan MinimumAlignedSyncSpacing => _minAlignedSpacing ?? base.MinimumAlignedSyncSpacing;

        protected override Task<DateTime?> GetAlignedSyncTimeAsync(
            IServiceProvider scopeProvider,
            TestConnectorConfig config,
            DateTime now,
            CancellationToken cancellationToken) =>
            _alignedSync is null
                ? base.GetAlignedSyncTimeAsync(scopeProvider, config, now, cancellationToken)
                : Task.FromResult(_alignedSync(now));

        public SyncResult Result { get; set; }

        /// <summary>Number of times PerformSyncAsync has been entered (across all tenants).</summary>
        public int CallCount => _callCount;

        protected override async Task<SyncResult> PerformSyncAsync(
            IServiceProvider scopeProvider,
            TestConnectorConfig config,
            CancellationToken cancellationToken,
            ISyncProgressReporter? progressReporter = null)
        {
            var n = Interlocked.Increment(ref _callCount);
            _onSync?.Invoke();
            _onSyncScope?.Invoke(scopeProvider);

            // Simulate a stuck tenant (e.g. an auth-retry storm) that respects cancellation.
            if (n <= _hangFirstNCalls)
                await Task.Delay(Timeout.Infinite, cancellationToken);

            cancellationToken.ThrowIfCancellationRequested();
            _onSyncCompleted?.Invoke();
            return Result;
        }

        public new void RequestImmediateSync(Guid tenantId) => base.RequestImmediateSync(tenantId);
    }

    /// <summary>
    /// Runs <paramref name="sut"/> once for the tenant, in a scope opened as the scheduler opens one,
    /// by default at the tenant's phase after <see cref="Start"/>.
    /// </summary>
    private static async Task<JobOutcome> RunAsync(
        TestConnectorBackgroundService sut,
        IServiceProvider root,
        Guid tenantId,
        DateTimeOffset? startedAt = null,
        bool isActive = true,
        string slug = "test-tenant",
        CancellationToken ct = default)
    {
        var tenant = new TenantContext(tenantId, slug, "Test", isActive, false);
        await using var scope = TenantJobScope.Open(root, tenant, JobScheduler.AuditEndpointOf(sut.Name));
        return await sut.RunAsync(new JobRun(tenant, null, 0, scope.ServiceProvider, startedAt ?? Start + PhaseOf(tenantId)), ct);
    }

    private static DateTimeOffset DueAt(JobOutcome outcome) =>
        outcome.Should().BeOfType<JobOutcome.Resumed>().Subject.NextDueAt;

    private static TimeSpan PhaseOf(Guid tenantId) => JobPhase.Of(JobName, tenantId, TimeSpan.FromMinutes(1));

    private static IServiceProvider BuildServiceProvider(
        SqliteTestDatabase db,
        Mock<IConnectorConfigurationService> configServiceMock,
        TestConnectorConfig config,
        Action? onConfigLoad = null,
        IConnectorTokenCache? tokenCache = null,
        Exception? configLoadFailure = null,
        StoredSignInHolds? holds = null,
        IGlucosePublisher? glucose = null,
        SourcePace? pace = null,
        IConnectorSignInNotices? notices = null)
    {
        var services = new ServiceCollection();
        services.AddSingleton(notices ?? new RecordingSignInNotices());
        if (glucose is not null)
            services.AddSingleton(glucose);

        // Registered unconditionally, as production does: a harness that leaves it out would let
        // every test that does not pass one run down a path production never takes.
        services.AddSingleton(tokenCache ?? new ConnectorTokenCache(TimeProvider.System));
        services.AddSingleton(pace ?? new SourcePace(TimeProvider.System));

        db.AddToServices(services);

        var stored = holds ?? new StoredSignInHolds();
        services.AddScoped(_ => stored.Open());

        services.AddScoped<ITenantAccessor, HttpContextTenantAccessor>();
        services.AddScoped(sp => new TenantReadContext(
            sp.GetRequiredService<ITenantAccessor>(), null, sp.GetRequiredService<IAuditContext>()));

        services.AddScoped<IConnectorConfigurationService>(_ => configServiceMock.Object);
        services.AddScoped<IAuditContext, AuditContext>();
        services.AddScoped<IConnectorConfigurationLoader<TestConnectorConfig>>(
            _ => new TestConfigLoader(config, onConfigLoad, configLoadFailure));

        return services.BuildServiceProvider();
    }

    /// <summary>Config-service mock that reports the test connector as configured and enabled.</summary>
    private static Mock<IConnectorConfigurationService> BuildEnabledConfigMock()
    {
        var mock = new Mock<IConnectorConfigurationService>();
        mock.Setup(x => x.GetConfigurationAsync("TestConnector", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ConnectorConfigurationResponse
            {
                ConnectorName = "TestConnector",
                IsActive = true,
                Configuration = JsonDocument.Parse("{\"enabled\": true, \"syncIntervalMinutes\": 5}")
            });
        mock.Setup(x => x.GetSecretsAsync("TestConnector", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Dictionary<string, string>());
        mock.Setup(x => x.UpdateHealthStateAsync(
                It.IsAny<string>(), It.IsAny<DateTime?>(), It.IsAny<DateTime?>(),
                It.IsAny<string?>(), It.IsAny<ConnectorSyncReason?>(), It.IsAny<ConnectorFailedRead?>(), It.IsAny<DateTime?>(), It.IsAny<bool?>(),
                It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        return mock;
    }

    private static TestConnectorConfig Enabled(int intervalMinutes = 5) =>
        new() { Enabled = true, SyncIntervalMinutes = intervalMinutes };

    private static (Guid Tenant, SqliteTestDatabase Db) Tenant()
    {
        var tenantId = Guid.NewGuid();
        return (tenantId, TestDbContextFactory.CreateSqlite().SeedTenant(tenantId, "test-tenant"));
    }

    private static void VerifyHealth(
        Mock<IConnectorConfigurationService> mock, string? message, bool healthy, string because = "",
        ConnectorSyncReason? reason = null)
    {
        mock.Verify(
            x => x.UpdateHealthStateAsync(
                "TestConnector", It.IsAny<DateTime?>(), It.IsAny<DateTime?>(),
                message, reason, It.IsAny<ConnectorFailedRead?>(), It.IsAny<DateTime?>(), healthy, It.IsAny<CancellationToken>()),
            Times.Once,
            because);
    }

    /// <summary>
    /// The unhealthy write a thrown sync leaves, made once and with <paramref name="token"/>: a
    /// stopping token is already cancelled by the time a timeout is recorded.
    /// </summary>
    private static void VerifyUnhealthyWrite(
        Mock<IConnectorConfigurationService> mock, string message, ConnectorSyncReason reason,
        CancellationToken token = default)
    {
        mock.Verify(
            x => x.UpdateHealthStateAsync(
                "TestConnector", null, null, message, reason,
                It.IsAny<ConnectorFailedRead?>(),
                It.Is<DateTime?>(at => at.HasValue && at.Value != DateTime.MinValue), false, token),
            Times.Once);
    }

    private static int HealthWrites(Mock<IConnectorConfigurationService> mock) =>
        mock.Invocations.Count(i => i.Method.Name == nameof(IConnectorConfigurationService.UpdateHealthStateAsync));

    [Fact]
    public void TheJob_IsNamedAfterTheConnector_EnrolsEveryTenant_AndBacksOffNoLongerThanFifteenMinutes()
    {
        var sut = new TestConnectorBackgroundService(new SyncResult(), NullLogger.Instance);

        sut.Name.Should().Be(JobName, "the job name is the audit endpoint a manual sync is attributed under");
        sut.Enrolment.Should().Be(JobEnrolment.PerTenant);
        sut.MaxBackoff.Should().Be(TimeSpan.FromMinutes(15));
        sut.Spread.Should().Be(TimeSpan.FromMinutes(1));
        sut.MaxConcurrency.Should().Be(8, "a connector whose tenants are all stuck leaves slots to the other jobs");
    }

    [Fact]
    public async Task AScheduledSync_RunsAsACallOfItsTenantAndConnector()
    {
        var (tenant, db) = Tenant();
        using var _ = db;
        ConnectorCall? during = null;
        var sut = new TestConnectorBackgroundService(
            new SyncResult { Success = true }, NullLogger.Instance, onSync: () => during = ConnectorCall.Current);

        await RunAsync(sut, BuildServiceProvider(db, BuildEnabledConfigMock(), Enabled()), tenant);

        during.Should().NotBeNull("the capture handler learns the tenant and connector of a sync from it");
        during!.TenantId.Should().Be(tenant);
        during.ConnectorId.Should().Be("testconnector");
        during.IsScheduled.Should().BeTrue("a run the scheduler brings back ends on a limit instead of waiting it out");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AScheduledSync_HoldsThePrivateAddressPermit_WhereItsAddressesAreApproved(bool approved)
    {
        var (tenant, db) = Tenant();
        using var _ = db;
        IReadOnlyCollection<string>? during = null;
        var sut = new TestConnectorBackgroundService(
            new SyncResult { Success = true }, NullLogger.Instance,
            onSync: () => during = Nocturne.Infrastructure.Outbound.PrivateAddressPermit.Origins);
        var config = Enabled();
        if (approved)
            config.ApproveOrigins(["http://192.168.1.20:1337"]);

        await RunAsync(sut, BuildServiceProvider(db, BuildEnabledConfigMock(), config), tenant);

        during.Should().Equal(approved ? ["http://192.168.1.20:1337"] : []);
    }

    [Fact]
    public async Task FailedSync_WithErrors_PropagatesErrorMessagesToHealthState()
    {
        var (tenant, db) = Tenant();
        using var _ = db;
        var configServiceMock = BuildEnabledConfigMock();
        var sut = new TestConnectorBackgroundService(
            new SyncResult { Success = false, Message = "Fallback message", Errors = ["Connection refused", "Timeout after 30s"] },
            NullLogger.Instance);

        await RunAsync(sut, BuildServiceProvider(db, configServiceMock, Enabled()), tenant);

        VerifyHealth(configServiceMock, "Connection refused; Timeout after 30s", healthy: false,
            "the specific error messages from SyncResult.Errors reach the health state",
            ConnectorSyncReason.Failed);
    }

    /// <summary>
    /// A repeated error must reach the health message once, and two errors that differ only in case
    /// are different errors; see <c>ConnectorConfigurationEntity.LastErrorMessageMaxLength</c>.
    /// </summary>
    [Fact]
    public async Task FailedSync_WithRepeatedErrors_JoinsEachDistinctMessageOnceCaseSensitively()
    {
        var (tenant, db) = Tenant();
        using var _ = db;
        var configServiceMock = BuildEnabledConfigMock();
        var sut = new TestConnectorBackgroundService(
            new SyncResult
            {
                Success = false,
                Message = "Fallback message",
                Errors =
                [
                    .. Enumerable.Repeat("StateSpans publish failed", 20),
                    .. Enumerable.Repeat("statespans publish failed", 20),
                ]
            },
            NullLogger.Instance);

        await RunAsync(sut, BuildServiceProvider(db, configServiceMock, Enabled()), tenant);

        VerifyHealth(configServiceMock, "StateSpans publish failed; statespans publish failed", healthy: false,
            "identical chunk errors collapse to one entry, but a case difference is a different error",
            ConnectorSyncReason.Failed);
    }

    [Theory]
    [InlineData(ConnectorSyncReason.FetchFailed)]
    [InlineData(ConnectorSyncReason.PublishFailed)]
    [InlineData(ConnectorSyncReason.RequestRefused)]
    public async Task FailedSync_StoresTheReasonTheRunReported(ConnectorSyncReason reason)
    {
        var (tenant, db) = Tenant();
        using var _ = db;
        var configServiceMock = BuildEnabledConfigMock();
        var sut = new TestConnectorBackgroundService(
            new SyncResult { Success = false, Reason = reason, Errors = ["detail"] }, NullLogger.Instance);

        await RunAsync(sut, BuildServiceProvider(db, configServiceMock, Enabled()), tenant);

        VerifyHealth(configServiceMock, "detail", healthy: false, reason: reason);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FailedSync_StoresTheFailedReadUnlessTheSignInFailed(bool signInFailed)
    {
        var (tenant, db) = Tenant();
        using var _ = db;
        var configServiceMock = BuildEnabledConfigMock();
        var tokenCache = new ConnectorTokenCache(TimeProvider.System);
        var read = new ConnectorFailedRead(ConnectorRead.Profiles, 400);
        var sut = FailingSync(
            tenant,
            new SyncResult { Success = false, Reason = ConnectorSyncReason.FetchFailed, FailedRead = read, Errors = ["detail"] },
            onSync: () => tokenCache.SetSignInFailure(
                "TestConnector", tenant, signInFailed ? ConnectorSyncReason.SignInUnavailable : null));

        await RunAsync(sut, BuildServiceProvider(db, configServiceMock, Enabled(), tokenCache: tokenCache), tenant);

        configServiceMock.Verify(
            x => x.UpdateHealthStateAsync(
                "TestConnector", null, null, It.IsAny<string?>(),
                signInFailed ? ConnectorSyncReason.SignInUnavailable : ConnectorSyncReason.FetchFailed,
                signInFailed ? null : read,
                It.IsAny<DateTime?>(), false, It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task FailedSync_WithNoErrors_FallsBackToMessage()
    {
        var (tenant, db) = Tenant();
        using var _ = db;
        var configServiceMock = BuildEnabledConfigMock();
        var sut = new TestConnectorBackgroundService(
            new SyncResult { Success = false, Message = "Custom failure message", Errors = [] },
            NullLogger.Instance);

        await RunAsync(sut, BuildServiceProvider(db, configServiceMock, Enabled()), tenant);

        VerifyHealth(configServiceMock, "Custom failure message", healthy: false, reason: ConnectorSyncReason.Failed);
    }

    [Fact]
    public async Task FailedSync_WithNoErrorsAndNoMessage_FallsBackToDefault()
    {
        var (tenant, db) = Tenant();
        using var _ = db;
        var configServiceMock = BuildEnabledConfigMock();
        var sut = new TestConnectorBackgroundService(
            new SyncResult { Success = false, Message = "", Errors = [] },
            NullLogger.Instance);

        await RunAsync(sut, BuildServiceProvider(db, configServiceMock, Enabled()), tenant);

        VerifyHealth(configServiceMock, "Sync failed", healthy: false, reason: ConnectorSyncReason.Failed);
    }

    private static TestConnectorBackgroundService FailingSync(
        Guid tenant, SyncResult? result = null, IJobLedger? ledger = null, Action? onSync = null) =>
        new(
            result ?? new SyncResult { Success = false, Message = "down" },
            NullLogger.Instance,
            onSync: onSync,
            ledger: ledger,
            timeProvider: new FakeTimeProvider(Start + PhaseOf(tenant)));

    /// <summary>
    /// A sync that ran and reported failure is not a failed run: its health says what went wrong, and
    /// while the backoff is shorter than the interval the interval stands.
    /// </summary>
    [Fact]
    public async Task FirstFailedSync_ComesDueAgainAfterItsInterval()
    {
        var (tenant, db) = Tenant();
        using var _ = db;
        var sut = FailingSync(tenant);

        var outcome = await RunAsync(sut, BuildServiceProvider(db, BuildEnabledConfigMock(), Enabled()), tenant);

        DueAt(outcome).Should().Be(Start + TimeSpan.FromMinutes(5) + PhaseOf(tenant));
    }

    /// <summary>
    /// Failures in a row back off as a thrown sync does, from the scheduler's first backoff and up to
    /// <see cref="ConnectorBackgroundService{TConfig}.ConnectorMaxBackoff"/>.
    /// </summary>
    [Theory]
    [InlineData(1, 1)]
    [InlineData(2, 2)]
    [InlineData(3, 4)]
    [InlineData(4, 8)]
    [InlineData(5, 15)]
    [InlineData(9, 15)]
    public async Task FailedSyncsInARow_ComeDueAfterTheSchedulersBackoff(int failures, int minutes)
    {
        var (tenant, db) = Tenant();
        using var _ = db;
        var sut = FailingSync(tenant);
        var root = BuildServiceProvider(db, BuildEnabledConfigMock(), Enabled(1));

        JobOutcome? outcome = null;
        for (var i = 0; i < failures; i++)
            outcome = await RunAsync(sut, root, tenant);

        DueAt(outcome!).Should().Be(Start + PhaseOf(tenant) + TimeSpan.FromMinutes(minutes));
    }

    [Fact]
    public async Task ABackoffShorterThanTheInterval_LeavesTheIntervalInCharge()
    {
        var (tenant, db) = Tenant();
        using var _ = db;
        var sut = FailingSync(tenant);
        var root = BuildServiceProvider(db, BuildEnabledConfigMock(), Enabled(60));

        JobOutcome? outcome = null;
        for (var i = 0; i < 4; i++)
            outcome = await RunAsync(sut, root, tenant);

        DueAt(outcome!).Should().Be(Start + TimeSpan.FromHours(1) + PhaseOf(tenant));
    }

    /// <summary>
    /// A limit most often ends at the next turn, so it is a failed connection only once the readings, or the
    /// last sync that brought everything, are old.
    /// Any other failure is shown at once.
    /// </summary>
    [Theory]
    [InlineData(ConnectorSyncReason.RateLimited, 14, 14, false, false)]
    [InlineData(ConnectorSyncReason.RateLimited, 14, 14, true, false)]
    [InlineData(ConnectorSyncReason.RateLimited, 16, 14, false, true)]
    [InlineData(ConnectorSyncReason.RateLimited, 16, 14, true, true)]
    [InlineData(ConnectorSyncReason.RateLimited, 14, 16, false, true)]
    [InlineData(ConnectorSyncReason.RateLimited, null, 14, false, true)]
    [InlineData(ConnectorSyncReason.SourceUnavailable, 14, 14, false, true)]
    [InlineData(ConnectorSyncReason.SourceUnavailable, 14, 14, true, true)]
    public async Task ALimit_IsShownAsAFailureOnlyOnceTheReadingsAreOld(
        ConnectorSyncReason reason, int? newestMinutesAgo, int workedMinutesAgo, bool throws, bool shown)
    {
        var (tenant, db) = Tenant();
        using var _ = db;
        var health = BuildEnabledConfigMock();
        health.Setup(h => h.GetHealthStateAsync("TestConnector", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ConnectorHealthStateDto { LastSuccessfulSync = Start.UtcDateTime.AddMinutes(-workedMinutesAgo) });
        var clock = new FakeTimeProvider(Start);
        var sut = new TestConnectorBackgroundService(
            new SyncResult { Success = false, Reason = reason },
            NullLogger.Instance,
            onSync: () =>
            {
                if (throws)
                    throw new SourceFetchException("refused", reason);
            },
            timeProvider: clock);
        var root = BuildServiceProvider(db, health, Enabled(), glucose: NewestReading(newestMinutesAgo));

        if (throws)
            await FluentActions.Awaiting(() => RunAsync(sut, root, tenant)).Should().ThrowAsync<SourceFetchException>();
        else
            await RunAsync(sut, root, tenant);

        health.Invocations.Count(i => i.Arguments.Contains(false)).Should().Be(shown ? 1 : 0);
    }

    /// <summary>A connector that lets the refusal through is brought back at its turn as well, not after a backoff.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ASyncEndedByTheLimitOfASharedSource_ComesDueAtItsTurn_AndWaitsForIt(bool throws)
    {
        var (tenant, db) = Tenant();
        using var _ = db;
        var clock = new FakeTimeProvider(Start);
        var pace = new SourcePace(clock, () => 1);
        var connection = new SourceConnection(tenant, "testconnector");
        pace.Asking(new SourceConnection(Guid.NewGuid(), "testconnector"), "source.example.org");
        var sut = new TestConnectorBackgroundService(
            new SyncResult { Success = false, Reason = ConnectorSyncReason.RateLimited },
            NullLogger.Instance,
            onSync: () =>
            {
                pace.Asking(connection, "source.example.org");
                pace.Refused(connection, clock.GetUtcNow(), null);
                if (throws)
                    throw new SourceFetchException("refused", ConnectorSyncReason.RateLimited);
            },
            timeProvider: clock);
        var root = BuildServiceProvider(db, BuildEnabledConfigMock(), Enabled(), pace: pace);

        var due = DueAt(await RunAsync(sut, root, tenant, Start));

        due.Should().BeOnOrAfter(Start + SourcePace.FirstHold).And.BeBefore(Start.AddMinutes(1));

        DueAt(await RunAsync(sut, root, tenant, Start)).Should().Be(due);
        sut.CallCount.Should().Be(1, "a run before the turn asks nothing");

        clock.SetUtcNow(due);
        await RunAsync(sut, root, tenant, due);
        sut.CallCount.Should().Be(2);
    }

    private static IGlucosePublisher NewestReading(int? minutesAgo)
    {
        var publisher = new Mock<IGlucosePublisher>();
        publisher.Setup(p => p.GetLatestSensorGlucoseTimestampAsync(
                It.IsAny<string>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(minutesAgo is { } ago ? Start.UtcDateTime.AddMinutes(-ago) : null);
        return publisher.Object;
    }

    /// <summary>
    /// A run that saved current glucose and failed on something else keeps its pace, or the readings, and
    /// the alerts on them, would come later because of data that has nothing to do with them. A run also
    /// saves the last readings again after the sensor stopped, which keeps no pace.
    /// </summary>
    [Theory]
    [InlineData(1, 15, ConnectorSyncReason.FetchFailed, 1)]
    [InlineData(1, 16, ConnectorSyncReason.FetchFailed, 8)]
    [InlineData(1, null, ConnectorSyncReason.FetchFailed, 8)]
    [InlineData(0, 5, ConnectorSyncReason.FetchFailed, 8)]
    [InlineData(1, 5, ConnectorSyncReason.RateLimited, 8)]
    public async Task FailedSyncsThatSavedCurrentGlucose_ComeDueAfterTheInterval(
        int glucose, int? newestMinutesAgo, ConnectorSyncReason reason, int minutes)
    {
        var (tenant, db) = Tenant();
        using var _ = db;
        var sut = FailingSync(tenant, new SyncResult
        {
            Success = false,
            Reason = reason,
            ItemsSynced = { [SyncDataType.Glucose] = glucose, [SyncDataType.Boluses] = 3 },
        });
        var publisher = new Mock<IGlucosePublisher>();
        publisher.Setup(p => p.GetLatestSensorGlucoseTimestampAsync(
                It.IsAny<string>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(newestMinutesAgo is { } ago ? (Start + PhaseOf(tenant)).UtcDateTime.AddMinutes(-ago) : null);
        var root = BuildServiceProvider(db, BuildEnabledConfigMock(), Enabled(1), glucose: publisher.Object);

        JobOutcome? outcome = null;
        for (var i = 0; i < 4; i++)
            outcome = await RunAsync(sut, root, tenant);

        DueAt(outcome!).Should().Be(Start + PhaseOf(tenant) + TimeSpan.FromMinutes(minutes));
    }

    [Fact]
    public async Task AFailedSignIn_CountsAsAFailureInARow()
    {
        var (tenant, db) = Tenant();
        using var _ = db;
        var tokenCache = new ConnectorTokenCache(TimeProvider.System);
        var sut = FailingSync(
            tenant, new SyncResult { Success = true },
            onSync: () => tokenCache.SetSignInFailure("TestConnector", tenant, ConnectorSyncReason.SignInUnavailable));
        var root = BuildServiceProvider(db, BuildEnabledConfigMock(), Enabled(1), tokenCache: tokenCache);

        await RunAsync(sut, root, tenant);
        var outcome = await RunAsync(sut, root, tenant);

        DueAt(outcome).Should().Be(Start + PhaseOf(tenant) + TimeSpan.FromMinutes(2));
    }

    [Fact]
    public async Task ASuccessfulSync_ClearsTheFailuresInARow()
    {
        var (tenant, db) = Tenant();
        using var _ = db;
        var sut = FailingSync(tenant);
        var root = BuildServiceProvider(db, BuildEnabledConfigMock(), Enabled(1));
        await RunAsync(sut, root, tenant);
        await RunAsync(sut, root, tenant);
        sut.Result = new SyncResult { Success = true };
        await RunAsync(sut, root, tenant);
        sut.Result = new SyncResult { Success = false, Message = "down" };

        var outcome = await RunAsync(sut, root, tenant);

        DueAt(outcome).Should().Be(Start + PhaseOf(tenant) + TimeSpan.FromMinutes(1));
    }

    [Fact]
    public async Task AFailureCount_BelongsToOneTenant()
    {
        var (tenant, db) = Tenant();
        using var _ = db;
        var other = Guid.NewGuid();
        var clock = new FakeTimeProvider(Start + TimeSpan.FromMinutes(1));
        var sut = new TestConnectorBackgroundService(
            new SyncResult { Success = false, Message = "down" }, NullLogger.Instance, timeProvider: clock);
        var root = BuildServiceProvider(db, BuildEnabledConfigMock(), Enabled(1));
        await RunAsync(sut, root, tenant);
        await RunAsync(sut, root, tenant);

        var outcome = await RunAsync(sut, root, other, slug: "other-tenant");

        DueAt(outcome).Should().Be(Start + TimeSpan.FromMinutes(2));
    }

    [Fact]
    public async Task ASkippedSync_KeepsItsIntervalAndDoesNotCountAsAFailure()
    {
        var (tenant, db) = Tenant();
        using var _ = db;
        var guard = new TenantRunGuard();
        var sut = new TestConnectorBackgroundService(
            new SyncResult { Success = false, Message = "down" }, NullLogger.Instance,
            runGuard: guard, timeProvider: new FakeTimeProvider(Start + PhaseOf(tenant)));
        var root = BuildServiceProvider(db, BuildEnabledConfigMock(), Enabled(1));
        await RunAsync(sut, root, tenant);
        await RunAsync(sut, root, tenant);

        JobOutcome skipped;
        using (guard.TryAcquire(tenant, "testconnector"))
            skipped = await RunAsync(sut, root, tenant);
        var next = await RunAsync(sut, root, tenant);

        DueAt(skipped).Should().Be(Start + TimeSpan.FromMinutes(1) + PhaseOf(tenant));
        DueAt(next).Should().Be(Start + PhaseOf(tenant) + TimeSpan.FromMinutes(4));
    }

    /// <summary>
    /// The write that fixes what made the sync fail starts the count again, so the next failure
    /// after it is not made to wait out the backoff the old settings earned.
    /// </summary>
    [Fact]
    public async Task AConfigurationWrite_ClearsTheFailuresInARow()
    {
        var (tenant, db) = Tenant();
        using var _ = db;
        var nudge = new ConnectorPollerNudge();
        var ledger = new Mock<IJobLedger>();
        var sut = new TestConnectorBackgroundService(
            new SyncResult { Success = false, Message = "down" }, NullLogger.Instance,
            nudge: nudge, ledger: ledger.Object, timeProvider: new FakeTimeProvider(Start + PhaseOf(tenant)));
        var root = BuildServiceProvider(db, BuildEnabledConfigMock(), Enabled(1));
        await RunAsync(sut, root, tenant);
        await RunAsync(sut, root, tenant);

        nudge.Invalidate("testconnector", tenant);
        var outcome = await RunAsync(sut, root, tenant);

        DueAt(outcome).Should().Be(Start + PhaseOf(tenant) + TimeSpan.FromMinutes(1));
    }

    [Fact]
    public async Task SuccessfulSync_ClearsErrorMessage_AndComesDueAfterItsIntervalAtTheTenantsPhase()
    {
        var (tenant, db) = Tenant();
        using var _ = db;
        var configServiceMock = BuildEnabledConfigMock();
        var sut = new TestConnectorBackgroundService(new SyncResult { Success = true, Message = "OK" }, NullLogger.Instance);

        var outcome = await RunAsync(sut, BuildServiceProvider(db, configServiceMock, Enabled()), tenant);

        VerifyHealth(configServiceMock, string.Empty, healthy: true, "the error message is cleared on a successful sync");
        DueAt(outcome).Should().Be(Start + TimeSpan.FromMinutes(5) + PhaseOf(tenant));
    }

    /// <summary>
    /// A run that starts early, or up to two polls late, comes due on the tenant's phase one interval
    /// on, so the tenant keeps its place among the others.
    /// </summary>
    [Theory]
    [InlineData(-20)]
    [InlineData(0)]
    [InlineData(4)]
    [InlineData(9)]
    public async Task ARunStartedNearItsPhase_ComesDueOnItOneIntervalOn(int secondsOff)
    {
        var (tenant, db) = Tenant();
        using var _ = db;
        var sut = new TestConnectorBackgroundService(new SyncResult { Success = true }, NullLogger.Instance);
        var onPhase = Start + PhaseOf(tenant);

        var outcome = await RunAsync(
            sut, BuildServiceProvider(db, BuildEnabledConfigMock(), Enabled()), tenant,
            startedAt: onPhase + TimeSpan.FromSeconds(secondsOff));

        DueAt(outcome).Should().Be(onPhase + TimeSpan.FromMinutes(5));
    }

    /// <summary>
    /// A run well off its phase (one a listener's event asked for) comes due at the first phase point
    /// a whole interval, less two of the scheduler's polls, after it: never sooner.
    /// </summary>
    [Theory]
    [InlineData(29, 1, 120)]
    [InlineData(31, 1, 120)]
    [InlineData(25, 5, 360)]
    public async Task ARunStartedOffItsPhase_ComesDueNoSoonerThanItsInterval(int secondsOff, int intervalMinutes, int dueSecondsAfterPhase)
    {
        var (tenant, db) = Tenant();
        using var _ = db;
        var sut = new TestConnectorBackgroundService(new SyncResult { Success = true }, NullLogger.Instance);
        var onPhase = Start + PhaseOf(tenant);
        var startedAt = onPhase + TimeSpan.FromSeconds(secondsOff);

        var outcome = await RunAsync(
            sut, BuildServiceProvider(db, BuildEnabledConfigMock(), Enabled(intervalMinutes)), tenant, startedAt: startedAt);

        DueAt(outcome).Should().Be(onPhase + TimeSpan.FromSeconds(dueSecondsAfterPhase));
        (DueAt(outcome) - startedAt).Should().BeGreaterThanOrEqualTo(TimeSpan.FromMinutes(intervalMinutes) - TimeSpan.FromSeconds(10));
    }

    [Fact]
    public void TwoTenants_HaveTheirOwnPhases()
    {
        var phases = Enumerable.Range(0, 20).Select(_ => PhaseOf(Guid.NewGuid())).ToList();

        phases.Should().OnlyContain(p => p >= TimeSpan.Zero && p < TimeSpan.FromMinutes(1));
        phases.Distinct().Should().HaveCountGreaterThan(1);
        PhaseOf(Guid.Parse("0190a3c4-0000-7000-8000-000000000001"))
            .Should().Be(PhaseOf(Guid.Parse("0190a3c4-0000-7000-8000-000000000001")), "a tenant keeps its phase");
    }

    /// <summary>
    /// A sync must leave one duration with the outcome and one slot-wait measurement, tagged with the
    /// connector and never the tenant.
    /// </summary>
    [Fact]
    public async Task SuccessfulSync_RecordsDurationAndSlotWait()
    {
        var (tenant, db) = Tenant();
        using var _ = db;
        using var factory = new TestMeterFactory();
        using var listener = new ConnectorMetricListener(factory);
        var budget = new ConnectorSyncBudget();
        var sut = new TestConnectorBackgroundService(
            new SyncResult { Success = true, Message = "OK" },
            NullLogger.Instance,
            budget: budget,
            metrics: new ConnectorSyncMetrics(factory, budget));

        await RunAsync(sut, BuildServiceProvider(db, BuildEnabledConfigMock(), Enabled()), tenant);

        listener.SlotWaits.Should().ContainSingle("a sync takes exactly one slot");
        listener.SlotWaits[0].Connector.Should().Be("TestConnector");
        listener.Durations.Should().ContainSingle("a sync is measured exactly once");
        listener.Durations[0].Connector.Should().Be("TestConnector");
        listener.Durations[0].Outcome.Should().Be("success");
    }

    [Fact]
    public async Task FailedSync_RecordsFailureOutcome()
    {
        var (tenant, db) = Tenant();
        using var _ = db;
        using var factory = new TestMeterFactory();
        using var listener = new ConnectorMetricListener(factory);
        var budget = new ConnectorSyncBudget();
        var sut = new TestConnectorBackgroundService(
            new SyncResult { Success = false, Errors = ["upstream refused"] },
            NullLogger.Instance,
            budget: budget,
            metrics: new ConnectorSyncMetrics(factory, budget));

        await RunAsync(sut, BuildServiceProvider(db, BuildEnabledConfigMock(), Enabled()), tenant);

        listener.Durations.Should().ContainSingle();
        listener.Durations[0].Outcome.Should().Be("failure");
    }

    /// <summary>
    ///     A connector that could not sign in has no token, so it fetches nothing and reports a run
    ///     that found no data — indistinguishable from a healthy source with nothing new. What the
    ///     token provider recorded about the sign-in is what has to override that.
    /// </summary>
    [Fact]
    public async Task FailedSignIn_MarksTheConnectorUnhealthy_EvenWhenTheRunReportedSuccess()
    {
        var (tenant, db) = Tenant();
        using var _ = db;
        var tokenCache = new ConnectorTokenCache(TimeProvider.System);
        var configServiceMock = BuildEnabledConfigMock();
        var sut = new TestConnectorBackgroundService(
            new SyncResult { Success = true, Message = "OK" }, NullLogger.Instance,
            onSync: () => tokenCache.SetSignInFailure("TestConnector", tenant, ConnectorSyncReason.SignInAccountLocked));

        await RunAsync(sut, BuildServiceProvider(db, configServiceMock, Enabled(), tokenCache: tokenCache), tenant);

        VerifyHealth(
            configServiceMock, "Sign-in failed: SignInAccountLocked", healthy: false,
            "a run that never signed in is not a healthy sync", ConnectorSyncReason.SignInAccountLocked);
    }

    /// <summary>
    ///     One tenant's failed sign-in says nothing about another's, and the two share both the cache
    ///     and the connector name that keys it.
    /// </summary>
    [Fact]
    public async Task FailedSignIn_ForOneTenant_LeavesTheOtherTenantHealthy()
    {
        Guid[] tenantIds = [Guid.NewGuid(), Guid.NewGuid()];
        using var db = TestDbContextFactory.CreateSqlite()
            .SeedTenant(tenantIds[0], "tenant-a")
            .SeedTenant(tenantIds[1], "tenant-b");
        var tokenCache = new ConnectorTokenCache(TimeProvider.System);
        var configServiceMock = BuildEnabledConfigMock();
        var root = BuildServiceProvider(db, configServiceMock, Enabled(), tokenCache: tokenCache);
        var sut = new TestConnectorBackgroundService(
            new SyncResult { Success = true, Message = "OK" }, NullLogger.Instance,
            onSyncScope: scope =>
            {
                if (scope.GetRequiredService<ITenantAccessor>().TenantId == tenantIds[0])
                    tokenCache.SetSignInFailure("TestConnector", tenantIds[0], ConnectorSyncReason.SignInUnavailable);
            });

        await RunAsync(sut, root, tenantIds[0], slug: "tenant-a");
        await RunAsync(sut, root, tenantIds[1], slug: "tenant-b");

        VerifyHealth(
            configServiceMock, "Sign-in failed: SignInUnavailable", healthy: false, "the tenant whose sign-in failed",
            ConnectorSyncReason.SignInUnavailable);
        VerifyHealth(configServiceMock, string.Empty, healthy: true, "the other tenant, whose sign-in was never in question");
    }

    /// <summary>
    ///     A token provider's verdict on the source's answer reaches the stored health unchanged:
    ///     only a refusal is stored as one, and any other answer never names the credentials.
    /// </summary>
    [Theory]
    [InlineData(System.Net.HttpStatusCode.Unauthorized, ConnectorSyncReason.SignInCredentialsRefused)]
    [InlineData(System.Net.HttpStatusCode.NotFound, ConnectorSyncReason.SignInUnavailable)]
    public async Task ATokenProvidersRefusal_IsStoredAsItsReason(
        System.Net.HttpStatusCode answer, ConnectorSyncReason stored)
    {
        var (tenant, db) = Tenant();
        using var _ = db;
        var tokenCache = new ConnectorTokenCache(TimeProvider.System);
        var configServiceMock = BuildEnabledConfigMock();
        var sut = new TestConnectorBackgroundService(
            new SyncResult { Success = true, Message = "OK" },
            NullLogger.Instance,
            onSyncScope: scope =>
            {
                using var provider = new AnsweringTokenProvider(
                    answer, scope.GetRequiredService<IConnectorTokenCache>(), scope.GetRequiredService<ITenantAccessor>());
                provider.GetValidTokenAsync(new TestConnectorConfig()).GetAwaiter().GetResult();
            });

        await RunAsync(sut, BuildServiceProvider(db, configServiceMock, Enabled(), tokenCache: tokenCache), tenant);

        VerifyHealth(configServiceMock, $"Sign-in failed: {stored}", healthy: false, reason: stored);
    }

    /// <summary>
    ///     A refusal is not carried into a later run that failed for another cause: an outage after a
    ///     refused password is stored as the outage, not as the refusal.
    /// </summary>
    [Fact]
    public async Task ARefusalThenAnOutage_StoresTheOutage()
    {
        var (tenant, db) = Tenant();
        using var _ = db;
        var tokenCache = new ConnectorTokenCache(TimeProvider.System);
        var configServiceMock = BuildEnabledConfigMock();
        var holds = new StoredSignInHolds();
        var root = BuildServiceProvider(db, configServiceMock, Enabled(), tokenCache: tokenCache, holds: holds);

        TestConnectorBackgroundService SigningIn(System.Net.HttpStatusCode answer, SyncResult result) =>
            new(result, NullLogger.Instance, onSyncScope: scope =>
            {
                using var provider = new AnsweringTokenProvider(
                    answer, scope.GetRequiredService<IConnectorTokenCache>(), scope.GetRequiredService<ITenantAccessor>());
                provider.GetValidTokenAsync(new TestConnectorConfig { MaxRetryAttempts = 3 }).GetAwaiter().GetResult();
            });

        await RunAsync(SigningIn(System.Net.HttpStatusCode.Unauthorized, new SyncResult { Success = true }), root, tenant);
        holds.Rows.Clear();
        await RunAsync(
            SigningIn(
                System.Net.HttpStatusCode.ServiceUnavailable,
                new SyncResult
                {
                    Success = false,
                    Reason = ConnectorSyncReason.SignInUnavailable,
                    Message = "Sign-in failed: SignInUnavailable"
                }),
            root,
            tenant);

        VerifyHealth(
            configServiceMock, "Sign-in failed: SignInCredentialsRefused", healthy: false,
            "the first run was refused", ConnectorSyncReason.SignInCredentialsRefused);
        VerifyHealth(
            configServiceMock, "Sign-in failed: SignInUnavailable", healthy: false,
            "the second run ran out of attempts on 503s, which proves nothing about the credentials",
            ConnectorSyncReason.SignInUnavailable);
    }

    /// <summary>
    ///     Scheduled runs of one tenant against a source that answers each sign-in with what
    ///     <see cref="Answer"/> says. Every run has its own poller, token cache and scope, as after a
    ///     restart or on another instance.
    /// </summary>
    private sealed class HeldRuns : IDisposable
    {
        private readonly SqliteTestDatabase _db;
        private readonly Guid _tenant;

        public HeldRuns() => (_tenant, _db) = Tenant();

        public FakeTimeProvider Clock { get; } = new(Start);
        public TestConnectorConfig Config { get; set; } = Enabled();
        public Mock<IConnectorConfigurationService> Health { get; } = BuildEnabledConfigMock();
        public ConnectorHealthStateDto Shown { get; } = new() { IsHealthy = true };

        /// <summary>Why the source refuses a sign-in, or null when it accepts it.</summary>
        public ConnectorSyncReason? Answer { get; set; }

        /// <summary>Whether the failure is the run's own reason, as of a connector with no token provider.</summary>
        public bool WithoutTokenProvider { get; init; }

        /// <summary>What the run throws after its sign-in.</summary>
        public Exception? Throws { get; init; }

        public int SignIns { get; private set; }

        public RecordingSignInNotices Notices { get; } = new();

        public StoredSignInHolds Holds => _holds ??= new StoredSignInHolds(Clock);
        private StoredSignInHolds? _holds;

        public async Task<JobOutcome> RunAsync(int times = 1)
        {
            Health.Setup(h => h.GetHealthStateAsync("TestConnector", It.IsAny<CancellationToken>())).ReturnsAsync(Shown);
            JobOutcome? outcome = null;
            for (var i = 0; i < times; i++)
            {
                var cache = new ConnectorTokenCache(Clock);
                var result = new SyncResult { Success = Answer is null, Reason = WithoutTokenProvider ? Answer : null };
                var poller = new TestConnectorBackgroundService(
                    result, NullLogger.Instance, timeProvider: Clock, onSync: () =>
                    {
                        SignIns++;
                        if (!WithoutTokenProvider)
                            cache.SetSignInFailure("TestConnector", _tenant, Answer);
                        if (Throws is { } thrown)
                            throw thrown;
                    });
                var root = BuildServiceProvider(_db, Health, Config, tokenCache: cache, holds: Holds, notices: Notices);
                outcome = await ConnectorBackgroundServiceTests.RunAsync(poller, root, _tenant, Clock.GetUtcNow());
                Clock.Advance(TimeSpan.FromMinutes(5));
            }

            return outcome!;
        }

        public void Dispose() => _db.Dispose();
    }

    [Theory]
    [InlineData(ConnectorSyncReason.SignInCredentialsRefused, false)]
    [InlineData(ConnectorSyncReason.SignInWrongServer, false)]
    [InlineData(ConnectorSyncReason.GlookoTwoFactorRequired, false)]
    [InlineData(ConnectorSyncReason.SignInSecretRefused, true)]
    public async Task ARefusedCredential_IsSentOnceOverManyScheduledRuns(ConnectorSyncReason refusal, bool withoutTokenProvider)
    {
        using var runs = new HeldRuns { Answer = refusal, WithoutTokenProvider = withoutTokenProvider };

        var outcome = await runs.RunAsync(times: 300);

        runs.SignIns.Should().Be(1);
        DueAt(outcome).Should().BeAfter(runs.Clock.GetUtcNow() - TimeSpan.FromMinutes(5), "the row stays scheduled, so it sees the hold end");
        DueAt(outcome).Should().BeBefore(runs.Clock.GetUtcNow() + TimeSpan.FromMinutes(2));
    }

    [Theory]
    [InlineData(ConnectorSyncReason.SignInUnavailable)]
    [InlineData(ConnectorSyncReason.SignInBlocked)]
    [InlineData(ConnectorSyncReason.SignInAccountActionRequired)]
    [InlineData(ConnectorSyncReason.AccessRefused)]
    [InlineData(ConnectorSyncReason.SourceUnreachable)]
    [InlineData(ConnectorSyncReason.TimedOut)]
    public async Task AFailureThatIsNoRefusedSignIn_IsTriedAgain(ConnectorSyncReason reason)
    {
        using var runs = new HeldRuns { Answer = reason, WithoutTokenProvider = true };

        await runs.RunAsync(times: 3);

        runs.SignIns.Should().Be(3);
    }

    [Fact]
    public async Task ALockedAccount_IsAskedOnceMoreAfterTheWait_ThenNeverAgain()
    {
        using var runs = new HeldRuns { Answer = ConnectorSyncReason.SignInAccountLocked };

        await runs.RunAsync(times: 7);
        runs.SignIns.Should().Be(1, "35 minutes have not passed at the seventh run");

        await runs.RunAsync(times: 300);
        runs.SignIns.Should().Be(2);
    }

    [Fact]
    public async Task ALockThatEnded_LetsTheConnectorRunOn_AndALaterLockGetsItsOwnWait()
    {
        using var runs = new HeldRuns { Answer = ConnectorSyncReason.SignInAccountLocked };
        await runs.RunAsync(times: 7);
        runs.Answer = null;
        await runs.RunAsync(times: 3);
        runs.SignIns.Should().Be(4);

        runs.Answer = ConnectorSyncReason.SignInAccountLocked;
        await runs.RunAsync(times: 7);
        runs.SignIns.Should().Be(5);

        runs.Answer = null;
        await runs.RunAsync();
        runs.SignIns.Should().Be(6);
    }

    [Fact]
    public async Task AnUnreachableSourceAfterALock_DoesNotUseUpTheOneAttempt()
    {
        using var runs = new HeldRuns { Answer = ConnectorSyncReason.SignInAccountLocked };
        await runs.RunAsync(times: 7);
        runs.Answer = ConnectorSyncReason.SignInUnavailable;
        await runs.RunAsync(times: 2);
        runs.SignIns.Should().Be(3);

        runs.Answer = ConnectorSyncReason.SignInAccountLocked;
        await runs.RunAsync(times: 50);

        runs.SignIns.Should().Be(4);
    }

    [Fact]
    public async Task ARunThatThrowsAfterARefusal_IsHeld_AndShowsTheRefusal()
    {
        using var runs = new HeldRuns
        {
            Answer = ConnectorSyncReason.SignInCredentialsRefused,
            Throws = new HttpRequestException("later request failed"),
        };

        await FluentActions.Awaiting(() => runs.RunAsync()).Should().ThrowAsync<HttpRequestException>();
        await runs.RunAsync(times: 3);

        runs.SignIns.Should().Be(1);
        runs.Health.Verify(h => h.UpdateHealthStateAsync(
            "TestConnector", null, null, "HttpRequestException: later request failed",
            ConnectorSyncReason.SignInCredentialsRefused, It.IsAny<ConnectorFailedRead?>(), It.IsAny<DateTime?>(), false, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task ARefusedPassword_TellsTheOwnersFromTheRunThatIsHeld_UntilASignInWorks()
    {
        using var runs = new HeldRuns { Answer = ConnectorSyncReason.SignInCredentialsRefused };
        await runs.RunAsync();
        runs.Notices.Calls.Should().BeEmpty();

        await runs.RunAsync();
        runs.Notices.Calls.Should().Equal(("TestConnector", true));

        runs.Holds.Rows.Clear();
        runs.Answer = null;
        await runs.RunAsync();
        runs.Notices.Calls.Should().Equal(("TestConnector", true), ("TestConnector", false));
    }

    [Fact]
    public async Task ALockThatNocturneAsksOnceMore_TellsNobodyBeforeTheSecondLock()
    {
        using var runs = new HeldRuns { Answer = ConnectorSyncReason.SignInAccountLocked };

        await runs.RunAsync(times: 7);
        runs.Notices.Calls.Should().BeEmpty();

        await runs.RunAsync(times: 2);
        runs.Notices.Calls.Should().Equal(("TestConnector", true));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ASignInOnlyThePersonCanRenew_TellsTheOwnersAtOnce(bool withoutTokenProvider)
    {
        using var runs = new HeldRuns
        {
            Answer = ConnectorSyncReason.SignInReconnectRequired,
            WithoutTokenProvider = withoutTokenProvider,
        };

        await runs.RunAsync();

        runs.Notices.Calls.Should().Equal(("TestConnector", true));
    }

    /// <summary>An outage says nothing about the sign-in, so a standing notice stays and none is sent.</summary>
    [Fact]
    public async Task AnOutage_NeitherSendsNorEndsTheNotice()
    {
        using var runs = new HeldRuns { Answer = ConnectorSyncReason.SourceUnreachable };

        await runs.RunAsync(times: 3);

        runs.Notices.Calls.Should().BeEmpty();
    }

    [Fact]
    public async Task AConnectorThatIsTurnedOff_EndsTheNotice()
    {
        using var runs = new HeldRuns { Config = new TestConnectorConfig { Enabled = false } };

        await runs.RunAsync();

        runs.Notices.Calls.Should().Equal(("TestConnector", false));
    }

    /// <summary>
    /// A refused Google grant is dropped, so the runs after it read the connector as not connected. The health tells
    /// it from a person who disconnected.
    /// </summary>
    [Theory]
    [InlineData(ConnectorSyncReason.GoogleHealthNotConnected, ConnectorSyncReason.GoogleHealthReconnectRequired, true)]
    [InlineData(ConnectorSyncReason.GoogleHealthNotConnected, null, false)]
    [InlineData(ConnectorSyncReason.GoogleHealthNotConnected, ConnectorSyncReason.GoogleHealthRevokeInGoogle, false)]
    [InlineData(ConnectorSyncReason.GoogleHealthNotConnected, ConnectorSyncReason.GoogleHealthClientChanged, true)]
    [InlineData(ConnectorSyncReason.GoogleHealthNotConnected, ConnectorSyncReason.GoogleHealthExpiredSignin, null)]
    [InlineData(ConnectorSyncReason.GoogleHealthNotConnected, ConnectorSyncReason.GoogleHealthGoogleUnavailable, null)]
    [InlineData(ConnectorSyncReason.GoogleHealthClientChanged, null, true)]
    [InlineData(ConnectorSyncReason.UnreadableSettings, ConnectorSyncReason.SignInReconnectRequired, null)]
    [InlineData(ConnectorSyncReason.UnreadableAddress, null, null)]
    [InlineData(ConnectorSyncReason.NotSetUp, null, null)]
    [InlineData(ConnectorSyncReason.ServerSettingsForOneSite, null, null)]
    [InlineData(ConnectorSyncReason.OwnAddressNeedsOwnSecret, ConnectorSyncReason.OwnAddressNeedsOwnSecret, true)]
    [InlineData(ConnectorSyncReason.GoogleHealthNoClient, null, null)]
    public async Task AConnectorThatCannotSync_EndsTheNoticeOnlyForAPersonsChoice(
        ConnectorSyncReason stopped, ConnectorSyncReason? health, bool? sent)
    {
        var config = Enabled();
        config.StopSyncing(stopped);
        using var runs = new HeldRuns { Config = config };
        runs.Shown.LastErrorReason = health;
        runs.Shown.IsHealthy = health is null;

        await runs.RunAsync();

        runs.Notices.Calls.Should().Equal(sent is { } expected ? [("TestConnector", expected)] : []);
        HealthWrites(runs.Health).Should().Be(
            stopped == ConnectorSyncReason.GoogleHealthClientChanged ? 1 : 0,
            "an attempt to connect again drops the old grant, and only the health then names why it is gone");
    }

    /// <summary>A manual sync records no health, so without this the connector would read as healthy and never sync.</summary>
    [Fact]
    public async Task AHoldTheHealthDoesNotNameYet_IsShownOnce_AndIsNoSyncAttempt()
    {
        using var runs = new HeldRuns { Answer = ConnectorSyncReason.SignInCredentialsRefused };
        await runs.Holds.Open().StartIfRefusedAsync(
            runs.Config, ConnectorSyncReason.SignInCredentialsRefused, earlier: null);

        await runs.RunAsync();
        runs.Shown.IsHealthy = false;
        runs.Shown.LastErrorReason = ConnectorSyncReason.SignInCredentialsRefused;
        await runs.RunAsync(times: 3);

        runs.SignIns.Should().Be(0);
        HealthWrites(runs.Health).Should().Be(1);
        runs.Health.Verify(h => h.UpdateHealthStateAsync(
            "TestConnector", null, null, "Sign-in failed: SignInCredentialsRefused",
            ConnectorSyncReason.SignInCredentialsRefused, It.IsAny<ConnectorFailedRead?>(), It.IsAny<DateTime?>(), false, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task ARunThatNeverSignsIn_IsNotHeldForAnEarlierRunsRefusal()
    {
        var (tenant, db) = Tenant();
        using var _ = db;
        var tokenCache = new ConnectorTokenCache(TimeProvider.System);
        tokenCache.SetSignInFailure("TestConnector", tenant, ConnectorSyncReason.SignInCredentialsRefused);
        var holds = new StoredSignInHolds();
        var sut = new TestConnectorBackgroundService(new SyncResult { Success = true }, NullLogger.Instance);

        await RunAsync(sut, BuildServiceProvider(db, BuildEnabledConfigMock(), Enabled(), tokenCache: tokenCache, holds: holds), tenant);

        holds.Rows.Should().BeEmpty();
    }

    /// <summary>A sign-in whose source answers every attempt with <paramref name="answer"/>.</summary>
    private sealed class AnsweringTokenProvider(
        System.Net.HttpStatusCode answer, IConnectorTokenCache cache, ITenantAccessor tenant)
        : AuthTokenProviderBase<TestConnectorConfig>(
            new HttpClient(),
            cache,
            new ConnectorServerResolver<TestConnectorConfig>(null, null, null),
            tenant,
            NullLogger.Instance,
            Mock.Of<IRetryDelayStrategy>())
    {
        protected override string ConnectorName => "TestConnector";

        protected override async Task<(string? Token, DateTime ExpiresAt, IReadOnlyDictionary<string, string>? Metadata)> AcquireTokenAsync(
            TestConnectorConfig config, CancellationToken cancellationToken)
        {
            var token = await ExecuteWithRetryAsync<string>(
                _ => throw new HttpRequestException("answered", null, answer),
                LoginAttempts(config),
                "Test sign-in",
                cancellationToken);
            return (token, DateTime.MinValue, null);
        }
    }

    [Fact]
    public async Task TheSync_ReadsTheRowsTenant_ForRlsIsolation()
    {
        var (tenant, db) = Tenant();
        using var _ = db;
        Guid? capturedTenantId = null;
        var sut = new TestConnectorBackgroundService(
            new SyncResult { Success = true, Message = "OK" },
            NullLogger.Instance,
            onSyncScope: sp => capturedTenantId = sp.GetRequiredService<TenantReadContext>().TenantId);

        await RunAsync(sut, BuildServiceProvider(db, BuildEnabledConfigMock(), Enabled()), tenant);

        capturedTenantId.Should().Be(tenant, "the sync runs in the scope the scheduler opened for the row's tenant");
    }

    /// <summary>
    /// The budget is process-wide: a tenant sync in one poller holds a slot that a tenant sync in
    /// another poller has to wait for. The slot gates the tenant's config load, not just the sync
    /// proper — the config load is the connection the unconfigured majority of tenants open.
    /// </summary>
    [Fact]
    public async Task TheBudget_IsSharedAcrossPollers_ASecondPollerWaitsForASlot()
    {
        var (tenant, db) = Tenant();
        using var _ = db;
        var configServiceMock = BuildEnabledConfigMock();
        var budget = new ConnectorSyncBudget(slots: 1);
        using var firstCts = new CancellationTokenSource();

        var firstStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = new TestConnectorBackgroundService(
            new SyncResult { Success = true },
            NullLogger.Instance,
            onSync: () => firstStarted.TrySetResult(),
            perTenantTimeout: TimeSpan.FromSeconds(30),
            hangFirstNCalls: 1,
            budget: budget);

        var secondConfigLoads = 0;
        var secondDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var second = new TestConnectorBackgroundService(
            new SyncResult { Success = true },
            NullLogger.Instance,
            onSyncCompleted: () => secondDone.TrySetResult(),
            budget: budget);

        var firstRun = RunAsync(first, BuildServiceProvider(db, configServiceMock, Enabled()), tenant, ct: firstCts.Token);
        try
        {
            (await Task.WhenAny(firstStarted.Task, Task.Delay(Eventually.DefaultPatience)))
                .Should().Be(firstStarted.Task, "the first poller must take the only slot");

            var secondRun = RunAsync(
                second,
                BuildServiceProvider(db, configServiceMock, Enabled(), onConfigLoad: () => Interlocked.Increment(ref secondConfigLoads)),
                tenant);

            (await Task.WhenAny(secondDone.Task, Task.Delay(StaysQueuedFor)))
                .Should().NotBe(secondDone.Task, "the second poller's tenant must wait while the first poller holds the slot");
            secondConfigLoads.Should().Be(0, "the slot must be held before the tenant's config is loaded");
            budget.InFlight.Should().Be(1);

            await firstCts.CancelAsync();

            (await Task.WhenAny(secondDone.Task, Task.Delay(Eventually.DefaultPatience)))
                .Should().Be(secondDone.Task, "the slot the first poller released must go to the second");
            await secondRun;
            secondConfigLoads.Should().Be(1);
        }
        finally
        {
            await firstCts.CancelAsync();
            try { await firstRun; } catch (OperationCanceledException) { }
        }

        budget.InFlight.Should().Be(0, "every lease must be returned once the syncs are over");
    }

    /// <summary>
    /// Queueing for a slot is not the tenant's time: its <c>PerTenantSyncTimeout</c> starts once the
    /// slot is held, so a tenant that waited longer than the timeout still gets its full sync.
    /// </summary>
    [Fact]
    public async Task ThePerTenantTimeout_StartsOnlyOnceASlotIsHeld()
    {
        var (tenant, db) = Tenant();
        using var _ = db;
        var root = BuildServiceProvider(db, BuildEnabledConfigMock(), Enabled());
        var budget = new ConnectorSyncBudget(slots: 1);
        using var firstCts = new CancellationTokenSource();

        var firstStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = new TestConnectorBackgroundService(
            new SyncResult { Success = true },
            NullLogger.Instance,
            onSync: () => firstStarted.TrySetResult(),
            perTenantTimeout: TimeSpan.FromSeconds(30),
            hangFirstNCalls: 1,
            budget: budget);

        var secondDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var second = new TestConnectorBackgroundService(
            new SyncResult { Success = true },
            NullLogger.Instance,
            onSyncCompleted: () => secondDone.TrySetResult(),
            perTenantTimeout: TimeSpan.FromMilliseconds(200),
            budget: budget);

        var firstRun = RunAsync(first, root, tenant, ct: firstCts.Token);
        try
        {
            (await Task.WhenAny(firstStarted.Task, Task.Delay(Eventually.DefaultPatience)))
                .Should().Be(firstStarted.Task, "the first poller must take the only slot");

            var secondRun = RunAsync(second, root, tenant);

            // Hold the slot for well over the second poller's timeout before releasing it.
            await Task.Delay(TimeSpan.FromMilliseconds(800));
            await firstCts.CancelAsync();

            (await Task.WhenAny(secondDone.Task, Task.Delay(Eventually.DefaultPatience)))
                .Should().Be(secondDone.Task, "a tenant that queued longer than its timeout must still run once it holds a slot");
            await secondRun;
        }
        finally
        {
            await firstCts.CancelAsync();
            try { await firstRun; } catch (OperationCanceledException) { }
        }
    }

    /// <summary>
    /// A stuck tenant is cancelled at <c>PerTenantSyncTimeout</c> on the injected clock, so it cannot
    /// hold its slots for good, and the run fails so the ledger retries it after its backoff.
    /// </summary>
    [Fact]
    public async Task ASyncExceedingThePerTenantTimeout_IsCancelledAndFailsTheRun()
    {
        var (tenant, db) = Tenant();
        using var _ = db;
        var logger = new ListLogger();
        var budget = new ConnectorSyncBudget();
        var clock = new FakeTimeProvider(Start);
        var configServiceMock = BuildEnabledConfigMock();
        using var shutdown = new CancellationTokenSource();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sut = new TestConnectorBackgroundService(
            new SyncResult { Success = true },
            logger,
            onSync: () => started.TrySetResult(),
            perTenantTimeout: TimeSpan.FromMinutes(3),
            hangFirstNCalls: 1,
            budget: budget,
            timeProvider: clock);

        var run = RunAsync(sut, BuildServiceProvider(db, configServiceMock, Enabled()), tenant, ct: shutdown.Token);
        await started.Task.WaitAsync(Eventually.DefaultPatience);

        clock.Advance(TimeSpan.FromMinutes(3) - TimeSpan.FromSeconds(1));
        await Task.Delay(100);
        run.IsCompleted.Should().BeFalse("the timeout has not passed on the injected clock");

        clock.Advance(TimeSpan.FromSeconds(1));
        (await Task.WhenAny(run, Task.Delay(Eventually.DefaultPatience))).Should().Be(run, "the timeout ends the run");
        var thrown = await FluentActions.Awaiting(() => run).Should().ThrowAsync<TimeoutException>();
        logger.Messages.Should().Contain(m => m.Contains("exceeded"));
        budget.InFlight.Should().Be(0);

        thrown.Which.Message.Should().Be("The TestConnector sync exceeded 00:03:00.");
        VerifyUnhealthyWrite(
            configServiceMock, "The TestConnector sync exceeded 00:03:00.", ConnectorSyncReason.TimedOut, shutdown.Token);
    }

    /// <summary>
    /// A host stopping cancels the run and says nothing about the connector: the row keeps only the
    /// attempt written when the sync began.
    /// </summary>
    [Fact]
    public async Task AShutdownDuringASync_LeavesTheHealthRowWithOnlyTheAttempt()
    {
        var (tenant, db) = Tenant();
        using var _ = db;
        var configServiceMock = BuildEnabledConfigMock();
        using var shutdown = new CancellationTokenSource();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sut = new TestConnectorBackgroundService(
            new SyncResult { Success = true },
            NullLogger.Instance,
            onSync: () => started.TrySetResult(),
            hangFirstNCalls: 1);

        var run = RunAsync(sut, BuildServiceProvider(db, configServiceMock, Enabled()), tenant, ct: shutdown.Token);
        await started.Task.WaitAsync(Eventually.DefaultPatience);
        await shutdown.CancelAsync();

        await FluentActions.Awaiting(() => run).Should().ThrowAsync<OperationCanceledException>();

        HealthWrites(configServiceMock).Should().Be(1);
        configServiceMock.Verify(
            x => x.UpdateHealthStateAsync(
                "TestConnector", It.Is<DateTime?>(at => at.HasValue), null, null, null, It.IsAny<ConnectorFailedRead?>(), null, null, It.IsAny<CancellationToken>()),
            Times.Once);
    }

    /// <summary>
    /// A cancellation of neither the run's token nor the timeout's is not the per-tenant timeout, so
    /// it fails the run as itself rather than being reported as one, and marks the connector unhealthy.
    /// </summary>
    [Fact]
    public async Task ASyncThrowingACancellationNobodyAskedFor_FailsTheRunWithoutCallingItATimeout()
    {
        var (tenant, db) = Tenant();
        using var _ = db;
        var logger = new ListLogger();
        var configServiceMock = BuildEnabledConfigMock();
        var sut = new TestConnectorBackgroundService(
            new SyncResult { Success = true },
            logger,
            onSync: () => throw new OperationCanceledException("The operation was canceled."));

        var run = () => RunAsync(sut, BuildServiceProvider(db, configServiceMock, Enabled()), tenant);

        await run.Should().ThrowAsync<OperationCanceledException>();
        logger.Messages.Should().NotContain(m => m.Contains("exceeded"));
        VerifyUnhealthyWrite(
            configServiceMock,
            "OperationCanceledException: The operation was canceled.",
            ConnectorSyncReason.Failed);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, ConnectorSyncReason.AccessRefused)]
    [InlineData(HttpStatusCode.TooManyRequests, ConnectorSyncReason.RateLimited)]
    [InlineData(null, ConnectorSyncReason.Failed)]
    public async Task ASyncThatThrows_FailsTheRunAndRecordsTheErrorOnTheHealthRow(
        HttpStatusCode? status, ConnectorSyncReason expected)
    {
        var (tenant, db) = Tenant();
        using var _ = db;
        var configServiceMock = BuildEnabledConfigMock();
        var failure = new HttpRequestException("The source refused.", null, status);
        var sut = new TestConnectorBackgroundService(
            new SyncResult { Success = true },
            NullLogger.Instance,
            onSync: () => throw failure);

        var run = () => RunAsync(sut, BuildServiceProvider(db, configServiceMock, Enabled()), tenant);

        (await run.Should().ThrowAsync<HttpRequestException>()).Which.Should().BeSameAs(failure);
        VerifyUnhealthyWrite(
            configServiceMock,
            "HttpRequestException: The source refused.",
            expected);
    }

    /// <summary>A configuration that cannot be read fails the run, which the ledger retries after its backoff.</summary>
    [Fact]
    public async Task AConfigurationThatCannotBeLoaded_FailsTheRunWithoutSyncing()
    {
        var (tenant, db) = Tenant();
        using var _ = db;
        var sut = new TestConnectorBackgroundService(new SyncResult { Success = true }, NullLogger.Instance);

        var run = () => RunAsync(
            sut,
            BuildServiceProvider(db, BuildEnabledConfigMock(), Enabled(),
                configLoadFailure: new InvalidOperationException("secrets unreadable")),
            tenant);

        await run.Should().ThrowAsync<InvalidOperationException>();
        sut.CallCount.Should().Be(0);
    }

    /// <summary>
    /// A tenant whose stored configuration is not usable (disabled, or no interval) is parked for a
    /// day, since it can become usable without a configuration write.
    /// </summary>
    [Theory]
    [InlineData(false, 5)]
    [InlineData(true, 0)]
    public async Task ATenantWithAnUnusableStoredConfiguration_IsNotSynced_AndParksForADay(bool enabled, int intervalMinutes)
    {
        var (tenant, db) = Tenant();
        using var _ = db;
        var configLoads = 0;
        var sut = new TestConnectorBackgroundService(new SyncResult { Success = true }, NullLogger.Instance);

        var outcome = await RunAsync(
            sut,
            BuildServiceProvider(db, BuildEnabledConfigMock(),
                new TestConnectorConfig { Enabled = enabled, SyncIntervalMinutes = intervalMinutes },
                onConfigLoad: () => Interlocked.Increment(ref configLoads)),
            tenant);

        sut.CallCount.Should().Be(0);
        configLoads.Should().Be(1);
        DueAt(outcome).Should().Be(Start + PhaseOf(tenant) + TimeSpan.FromDays(1));
    }

    /// <summary>
    /// Almost every tenant has no configuration for almost every connector. A tenant with none stored
    /// finishes its row: only a configuration write can store one, and that write's request reopens it.
    /// </summary>
    [Fact]
    public async Task ATenantWithNoStoredConfiguration_IsNotSynced_AndFinishesItsRow()
    {
        var (tenant, db) = Tenant();
        using var _ = db;
        var configService = BuildEnabledConfigMock();
        configService.Setup(x => x.GetConfigurationAsync("TestConnector", It.IsAny<CancellationToken>()))
            .ReturnsAsync((ConnectorConfigurationResponse?)null);
        var sut = new TestConnectorBackgroundService(new SyncResult { Success = true }, NullLogger.Instance);

        var outcome = await RunAsync(
            sut,
            BuildServiceProvider(db, configService, new TestConnectorConfig { Enabled = false, SyncIntervalMinutes = 5 }),
            tenant);

        sut.CallCount.Should().Be(0);
        outcome.Should().Be(JobOutcome.Done);
    }

    /// <summary>An inactive tenant's row is left to the scheduler, which does not claim it.</summary>
    [Fact]
    public void AnInactiveTenantsRow_IsNotClaimed() =>
        new TestConnectorBackgroundService(new SyncResult { Success = true }, NullLogger.Instance)
            .SkipsInactiveTenants.Should().BeTrue();

    /// <summary>
    /// A manual sync holds the same (tenant, connector) key the poller uses, so the run skips the
    /// tenant rather than queue behind it, and the tenant comes due on its interval.
    /// </summary>
    [Fact]
    public async Task WhenASyncIsAlreadyRunning_TheRunSkipsTheTenantWithoutWaiting()
    {
        var (tenant, db) = Tenant();
        using var _ = db;
        var guard = new TenantRunGuard();
        using var held = guard.TryAcquire(tenant, "testconnector");
        held.Should().NotBeNull();
        var logger = new ListLogger();
        var sut = new TestConnectorBackgroundService(new SyncResult { Success = true }, logger, runGuard: guard);

        var outcome = await RunAsync(sut, BuildServiceProvider(db, BuildEnabledConfigMock(), Enabled()), tenant);

        sut.CallCount.Should().Be(0, "a held key makes the run skip the tenant");
        logger.Messages.Should().Contain(m => m.Contains("skipped"));
        DueAt(outcome).Should().Be(Start + TimeSpan.FromMinutes(5) + PhaseOf(tenant));
    }

    private static TestConnectorBackgroundService AlignedPoller(
        Func<DateTime, DateTime?> alignedSync,
        SyncResult? syncResult = null,
        TimeSpan? minAlignedSpacing = null,
        TimeProvider? timeProvider = null) =>
        new(
            syncResult ?? new SyncResult { Success = true },
            NullLogger.Instance,
            alignedSync: alignedSync,
            minAlignedSpacing: minAlignedSpacing,
            timeProvider: timeProvider);

    /// <summary>
    /// A connector that knows when its source next has data brings the next run forward to then: the
    /// interval is the longest the tenant waits, not the shortest. The aligned time is spread by its
    /// own jitter, so it is not moved to the tenant's phase.
    /// </summary>
    [Fact]
    public async Task AnAlignedTimeBeforeTheInterval_IsWhenTheTenantComesDue()
    {
        var (tenant, db) = Tenant();
        using var _ = db;
        var clock = new FakeTimeProvider(Start);
        var aligned = Start.UtcDateTime.AddMinutes(10).AddSeconds(7);
        var sut = AlignedPoller(_ => aligned, minAlignedSpacing: TimeSpan.Zero, timeProvider: clock);

        var outcome = await RunAsync(sut, BuildServiceProvider(db, BuildEnabledConfigMock(), Enabled(60)), tenant);

        DueAt(outcome).Should().Be(new DateTimeOffset(aligned));
    }

    [Fact]
    public async Task AnAlignedTimeAfterTheInterval_LeavesTheIntervalInCharge()
    {
        var (tenant, db) = Tenant();
        using var _ = db;
        var clock = new FakeTimeProvider(Start);
        var sut = AlignedPoller(now => now.AddHours(2), minAlignedSpacing: TimeSpan.Zero, timeProvider: clock);

        var outcome = await RunAsync(sut, BuildServiceProvider(db, BuildEnabledConfigMock(), Enabled(60)), tenant);

        DueAt(outcome).Should().Be(Start + TimeSpan.FromHours(1) + PhaseOf(tenant));
    }

    /// <summary>A connector that answers "now" after every sync would otherwise be synced back to back.</summary>
    [Fact]
    public async Task AnAlignedTime_IsNeverSoonerThanTheMinimumSpacing()
    {
        var (tenant, db) = Tenant();
        using var _ = db;
        var clock = new FakeTimeProvider(Start);
        var sut = AlignedPoller(now => now, minAlignedSpacing: TimeSpan.FromMinutes(5), timeProvider: clock);

        var outcome = await RunAsync(sut, BuildServiceProvider(db, BuildEnabledConfigMock(), Enabled(60)), tenant);

        DueAt(outcome).Should().Be(Start + TimeSpan.FromMinutes(5));
    }

    /// <summary>
    /// Only a sync that succeeded says anything about the source's cadence; a failing source is left
    /// on the plain interval rather than retried at the aligned time.
    /// </summary>
    [Fact]
    public async Task AFailedSync_IsNotAligned()
    {
        var (tenant, db) = Tenant();
        using var _ = db;
        var asked = 0;
        var sut = AlignedPoller(
            now => { asked++; return now; },
            syncResult: new SyncResult { Success = false, Message = "down" },
            minAlignedSpacing: TimeSpan.Zero,
            timeProvider: new FakeTimeProvider(Start + PhaseOf(tenant)));

        var outcome = await RunAsync(sut, BuildServiceProvider(db, BuildEnabledConfigMock(), Enabled(60)), tenant);

        asked.Should().Be(0);
        DueAt(outcome).Should().Be(Start + TimeSpan.FromHours(1) + PhaseOf(tenant));
    }

    /// <summary>
    /// The alignment is an optimisation over a sync that already succeeded: when working it out
    /// fails, the sync is still reported healthy and the interval still applies.
    /// </summary>
    [Fact]
    public async Task AnAlignmentThatThrows_LeavesTheSyncHealthyAndTheIntervalInCharge()
    {
        var (tenant, db) = Tenant();
        using var _ = db;
        var configServiceMock = BuildEnabledConfigMock();
        var sut = AlignedPoller(_ => throw new InvalidOperationException("no readings table"), minAlignedSpacing: TimeSpan.Zero);

        var outcome = await RunAsync(sut, BuildServiceProvider(db, configServiceMock, Enabled(60)), tenant);

        VerifyHealth(configServiceMock, string.Empty, healthy: true);
        DueAt(outcome).Should().Be(Start + TimeSpan.FromHours(1) + PhaseOf(tenant));
    }

    /// <summary>
    /// The schedule must never hide a configuration the tenant just saved: the configuration
    /// service's cache-invalidation hook reaches the poller through <see cref="ConnectorPollerNudge"/>,
    /// which makes the tenant's row due a minute after each write, so the sync starts no sooner than
    /// a minute after the last write of the flow that made them.
    /// </summary>
    [Fact]
    public void AConfigurationWrite_MakesTheTenantDueAMinuteLater_EveryTime()
    {
        var tenant = Guid.NewGuid();
        var ledger = new Mock<IJobLedger>();
        var nudge = new ConnectorPollerNudge();
        _ = new TestConnectorBackgroundService(new SyncResult(), NullLogger.Instance, nudge: nudge, ledger: ledger.Object);

        // The configuration service names the connector as its row does, lower-case.
        nudge.Invalidate("testconnector", tenant);
        nudge.Invalidate("testconnector", tenant);

        ledger.Verify(l => l.RequestAsync(JobName, tenant, TimeSpan.FromMinutes(1), It.IsAny<CancellationToken>()), Times.Exactly(2));
    }

    /// <summary>
    /// A real-time listener's events make the tenant due now, once per debounce window, so a burst
    /// of upstream changes costs one sync.
    /// </summary>
    [Fact]
    public void AListenerEvent_MakesTheTenantDueNow_OncePerDebounceWindow()
    {
        var tenant = Guid.NewGuid();
        var ledger = new Mock<IJobLedger>();
        var clock = new FakeTimeProvider(Start);
        var sut = new TestConnectorBackgroundService(new SyncResult(), NullLogger.Instance, ledger: ledger.Object, timeProvider: clock);

        sut.RequestImmediateSync(tenant);
        clock.Advance(TimeSpan.FromSeconds(9));
        sut.RequestImmediateSync(tenant);
        ledger.Verify(l => l.RequestAsync(JobName, tenant, It.IsAny<CancellationToken>()), Times.Once);

        clock.Advance(TimeSpan.FromSeconds(1));
        sut.RequestImmediateSync(tenant);
        ledger.Verify(l => l.RequestAsync(JobName, tenant, It.IsAny<CancellationToken>()), Times.Exactly(2));
    }

    /// <summary>
    /// A configuration write's request is the only thing that reopens a finished row, so one the
    /// ledger refuses is tried again after each of <see cref="ConnectorBackgroundService{TConfig}.ConfigurationRequestRetryDelays"/>,
    /// and logged as an error once they run out.
    /// </summary>
    [Fact]
    public async Task AConfigurationWritesRequestTheLedgerRefuses_IsTriedAgain_ThenLoggedAsAnError()
    {
        var tenant = Guid.NewGuid();
        var ledger = new Mock<IJobLedger>();
        ledger.Setup(l => l.RequestAsync(It.IsAny<string>(), It.IsAny<Guid?>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("database down"));
        var clock = new FakeTimeProvider(Start);
        var logger = new ListLogger();
        var nudge = new ConnectorPollerNudge();
        _ = new TestConnectorBackgroundService(new SyncResult(), logger, nudge: nudge, ledger: ledger.Object, timeProvider: clock);

        nudge.Invalidate("testconnector", tenant);
        var delays = TestConnectorBackgroundService.ConfigurationRequestRetryDelays;
        await Eventually.UntilAsync("the first request", () => Task.FromResult(ledger.Invocations.Count == 1));
        for (var attempt = 2; attempt <= delays.Length + 1; attempt++)
        {
            var expected = attempt;
            var delay = delays[attempt - 2];
            logger.Errors.Should().BeEmpty();
            // The retry's timer may not exist yet when the call is seen, so time is moved on until it fires.
            await Eventually.UntilAsync(
                $"request attempt {expected}",
                () =>
                {
                    if (ledger.Invocations.Count >= expected)
                        return Task.FromResult(true);
                    clock.Advance(delay);
                    return Task.FromResult(false);
                });
        }

        await Eventually.UntilAsync(
            "the last attempt to be logged as an error",
            () => Task.FromResult(logger.Errors.Any(m => m.Contains("not until its configuration is written again"))));
        ledger.Verify(
            l => l.RequestAsync(JobName, tenant, TimeSpan.FromMinutes(1), It.IsAny<CancellationToken>()),
            Times.Exactly(delays.Length + 1));
    }

    [Fact]
    public void ARequestTheLedgerRefuses_IsLoggedAndLeftToTheTenantsDueTime()
    {
        var ledger = new Mock<IJobLedger>();
        ledger.Setup(l => l.RequestAsync(It.IsAny<string>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("database down"));
        var logger = new ListLogger();
        var sut = new TestConnectorBackgroundService(new SyncResult(), logger, ledger: ledger.Object);

        sut.Invoking(s => s.RequestImmediateSync(Guid.NewGuid())).Should().NotThrow();
        logger.Messages.Should().Contain(m => m.Contains("Could not request"));
    }

    /// <summary>
    /// A listener that has died must be evicted from the tracking dictionary and disposed so the next
    /// supervision pass can replace it, and the loss of real-time delivery must be visible in the log.
    /// </summary>
    [Fact]
    public async Task ListenerNeedsStart_DeadClient_EvictsDisposesAndLogs()
    {
        var logger = new ListLogger();
        var sut = new ListenerHelperService(logger);
        var tenantId = Guid.NewGuid();
        var client = new FakeListenerClient { IsAlive = false };
        sut.Clients[tenantId] = client;

        var needsStart = await sut.ListenerNeedsStartAsync(tenantId);

        Assert.True(needsStart);
        Assert.False(sut.Clients.ContainsKey(tenantId));
        Assert.Equal(1, client.DisposeCount);
        Assert.Contains(logger.Messages, m => m.Contains("no longer connected"));
    }

    /// <summary>
    /// A tenant whose listener is still connected must be left exactly as it is — no eviction, no
    /// dispose, and no second client registered on top of it.
    /// </summary>
    [Fact]
    public async Task ListenerNeedsStart_LiveClient_LeavesItRegistered()
    {
        var logger = new ListLogger();
        var sut = new ListenerHelperService(logger);
        var tenantId = Guid.NewGuid();
        var client = new FakeListenerClient { IsAlive = true };
        sut.Clients[tenantId] = client;

        var needsStart = await sut.ListenerNeedsStartAsync(tenantId);

        Assert.False(needsStart);
        Assert.Same(client, sut.Clients[tenantId]);
        Assert.Equal(0, client.DisposeCount);
        Assert.Empty(logger.Messages);
    }

    /// <summary>
    /// A tenant with no tracked listener at all — never started, or evicted by an earlier pass — needs one.
    /// </summary>
    [Fact]
    public async Task ListenerNeedsStart_NoTrackedClient_RequestsStart()
    {
        var sut = new ListenerHelperService(NullLogger.Instance);

        Assert.True(await sut.ListenerNeedsStartAsync(Guid.NewGuid()));
    }

    /// <summary>Stand-in for a real-time client whose liveness the test controls.</summary>
    private sealed class FakeListenerClient
    {
        public bool IsAlive { get; init; }

        public int DisposeCount { get; private set; }

        public Task DisposeAsync()
        {
            DisposeCount++;
            return Task.CompletedTask;
        }
    }

    /// <summary>Exposes the base class's real-time listener helper.</summary>
    private sealed class ListenerHelperService(ILogger logger)
        : ConnectorBackgroundService<TestConnectorConfig>(
            new ConnectorSyncBudget(),
            Mock.Of<IJobLedger>(),
            logger,
            TimeProvider.System)
    {
        public ConcurrentDictionary<Guid, FakeListenerClient> Clients { get; } = new();

        protected override Task<SyncResult> PerformSyncAsync(
            IServiceProvider scopeProvider,
            TestConnectorConfig config,
            CancellationToken cancellationToken,
            ISyncProgressReporter? progressReporter = null)
            => throw new NotSupportedException();

        public Task<bool> ListenerNeedsStartAsync(Guid tenantId)
            => ListenerNeedsStartAsync(Clients, tenantId, "test-tenant", c => c.IsAlive, c => c.DisposeAsync());
    }

    private sealed class TestConfigLoader(TestConnectorConfig config, Action? onLoad = null, Exception? failure = null)
        : IConnectorConfigurationLoader<TestConnectorConfig>
    {
        public Task<TestConnectorConfig> LoadForTenantAsync(CancellationToken ct)
        {
            onLoad?.Invoke();
            return failure is null ? Task.FromResult(config) : Task.FromException<TestConnectorConfig>(failure);
        }
    }
}
