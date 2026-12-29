using FluentAssertions;
using Microsoft.Extensions.Hosting.Internal;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.API.Models;
using Nocturne.API.Services.Connectors;
using Nocturne.Connectors.Core.Models;
using Nocturne.Core.Contracts.Connectors;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.Timezones;
using Nocturne.Core.Models.Connectors;
using Nocturne.Core.Models.Services;
using Nocturne.Core.Models.Timezones;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;

namespace Nocturne.API.Tests.Services.Connectors;

/// <summary>
/// A re-correction re-pulls a bounded window from every connector that reads the timeline, each from its own start,
/// on a stored record that outlives the request. Each <see cref="Process"/> is a service of its own over the one
/// store; how a run goes on after a stop is pinned by <see cref="ConnectorCursorResetJobServiceTests"/>.
/// </summary>
public sealed class TimezoneRecorrectionServiceTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 12, 1, 9, 0, 0, TimeSpan.Zero);
    private static readonly DateTime GlookoFrom = new(2026, 6, 17, 0, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime TandemFrom = new(2026, 6, 20, 0, 0, 0, DateTimeKind.Utc);

    private readonly Guid _tenantId = Guid.CreateVersion7();
    private readonly TimerObservingClock _clock = new(Now);
    private readonly SqliteTestDatabase _db;
    private readonly ConnectorResetJobRepository _records;
    private readonly ApplicationLifetime _host = new(NullLogger<ApplicationLifetime>.Instance);
    private readonly List<(string Connector, SyncRequest Request)> _synced = [];
    private readonly Dictionary<string, Func<CancellationToken, Task<SyncResult>>> _answers = [];
    private readonly List<TimezoneTimelineEntry> _history = [];
    private Func<string, bool> _canSync = _ => true;

    private IReadOnlyList<ConnectorTimelineReader> _readers =
    [
        new("glooko", "Glooko", GlookoFrom),
        new("tandem", "Tandem Source", TandemFrom),
    ];

    public TimezoneRecorrectionServiceTests()
    {
        _db = TestDbContextFactory.CreateSqliteWithTenant(_tenantId, "home");
        _records = new ConnectorResetJobRepository(new SuppliedContextFactory(() => _db.CreateContext(_tenantId)));
    }

    public void Dispose() => _db.Dispose();

    private TimezoneRecorrectionService Process(Guid? tenant = null)
    {
        var sync = new Mock<IConnectorSyncService>();
        sync.Setup(s => s.TriggerSyncAsync(It.IsAny<string>(), It.IsAny<SyncRequest>(), It.IsAny<CancellationToken>()))
            .Returns((string id, SyncRequest request, CancellationToken ct) =>
            {
                _synced.Add((id, request));
                return _answers.TryGetValue(id, out var answer) ? answer(ct) : Task.FromResult(new SyncResult { Success = true });
            });
        sync.Setup(s => s.CanSync(It.IsAny<string>())).Returns((string id) => _canSync(id));
        var configuration = new Mock<IConnectorConfigurationService>();
        configuration.Setup(c => c.GetTimelineReadersAsync(It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => _readers);
        var timeline = new Mock<ITimezoneTimelineService>();
        timeline.Setup(t => t.GetTimelineAsync(It.IsAny<CancellationToken>())).ReturnsAsync(() => [.. _history]);
        var accessor = new Mock<ITenantAccessor>();
        accessor.Setup(a => a.Context).Returns(new TenantContext(tenant ?? _tenantId, "home", "Home", true, false));
        return new TimezoneRecorrectionService(
            configuration.Object, sync.Object, _records, timeline.Object, accessor.Object, _host, _clock,
            NullLogger<TimezoneRecorrectionService>.Instance);
    }

    private void On(string connector, SyncResult result) => _answers[connector] = _ => Task.FromResult(result);

    private static Task<Recorrection> StartAsync(TimezoneRecorrectionService process, DateTime? from = null) =>
        process.StartAsync(from, CancellationToken.None);

    private Task<Recorrection> LatestAsync() => Process().GetLatestAsync(CancellationToken.None);

    private async Task<Recorrection> RunToEndAsync()
    {
        await StartAsync(Process());
        (await Process().RunAsync(CancellationToken.None)).Should().BeNull();
        return await LatestAsync();
    }

    [Fact]
    public async Task AStart_SyncsNothingItself_AndEveryConnectorWaits()
    {
        var started = await StartAsync(Process());

        _synced.Should().BeEmpty();
        started.IsRunning.Should().BeTrue();
        started.StartedAt.Should().Be(Now.UtcDateTime);
        started.Outcomes.Should().Equal(
            new RecorrectOutcome("glooko", "Glooko", RecorrectOutcomeKind.Waiting),
            new RecorrectOutcome("tandem", "Tandem Source", RecorrectOutcomeKind.Waiting));
        (await LatestAsync()).Should().BeEquivalentTo(started);
    }

    [Fact]
    public async Task ARequestThatIsCancelledAfterTheStart_DoesNotStopTheReimport()
    {
        using var request = new CancellationTokenSource();
        await Process().StartAsync(null, request.Token);
        await request.CancelAsync();

        (await Process().RunAsync(CancellationToken.None)).Should().BeNull();

        _synced.Select(s => s.Connector).Should().Equal("glooko", "tandem");
        var ended = await LatestAsync();
        ended.IsRunning.Should().BeFalse();
        ended.Outcomes.Should().OnlyContain(o => o.Outcome == RecorrectOutcomeKind.Resynced);
    }

    [Fact]
    public async Task ARun_ReSyncsEachConnectorFromTheStartItHadWhenThePersonStartedIt_ToNow()
    {
        await StartAsync(Process());
        _readers = [new("glooko", "Glooko", GlookoFrom.AddDays(9))];
        _clock.Advance(TimeSpan.FromHours(2));

        await Process().RunAsync(CancellationToken.None);

        _synced.Select(s => (s.Connector, s.Request.From)).Should().Equal(("glooko", GlookoFrom), ("tandem", TandemFrom));
        _synced.Should().OnlyContain(s =>
            s.Request.IsRecorrection && s.Request.To == Now.UtcDateTime.AddHours(2) && s.Request.DataTypes.Count == 0);
    }

    [Fact]
    public async Task ALowerBound_HoldsForEveryConnector()
    {
        var from = new DateTime(2026, 9, 1, 0, 0, 0, DateTimeKind.Utc);
        await StartAsync(Process(), from);

        await Process().RunAsync(CancellationToken.None);

        _synced.Select(s => s.Request.From).Should().Equal(from, from);
    }

    [Fact]
    public async Task WhileOneRuns_TheProgressOfEachConnectorIsRead_AndASecondStartStartsNothing()
    {
        var entered = new TaskCompletionSource();
        var glooko = new TaskCompletionSource<SyncResult>();
        _answers["glooko"] = _ =>
        {
            entered.SetResult();
            return glooko.Task;
        };
        var first = await StartAsync(Process());
        var run = Process().RunAsync(CancellationToken.None);
        await entered.Task;
        // Less than ConnectorResetRun.CancelPoll, whose read would share the one connection with the start below.
        _clock.Advance(TimeSpan.FromSeconds(1));

        var second = await StartAsync(Process());

        second.StartedAt.Should().Be(first.StartedAt);
        second.Outcomes.Select(o => o.Outcome).Should().Equal(RecorrectOutcomeKind.Running, RecorrectOutcomeKind.Waiting);
        glooko.SetResult(new SyncResult { Success = true });
        (await run).Should().BeNull();
        (await Process().RunAsync(CancellationToken.None)).Should().BeNull("no second re-import was stored");
        _synced.Select(s => s.Connector).Should().Equal("glooko", "tandem");
    }

    [Fact]
    public async Task OnceOneEnded_TheNextStartIsANewOne()
    {
        await RunToEndAsync();
        _clock.Advance(TimeSpan.FromMinutes(1));

        var second = await StartAsync(Process());

        second.IsRunning.Should().BeTrue();
        second.StartedAt.Should().Be(Now.UtcDateTime.AddMinutes(1));
        await Process().RunAsync(CancellationToken.None);
        _synced.Should().HaveCount(4);
    }

    [Fact]
    public async Task AConnectorAnotherSyncHolds_Waits_WhileTheOthersRun_AndIsTriedAgain()
    {
        On("glooko", new SyncResult { AlreadyRunning = true, Reason = ConnectorSyncReason.AlreadyRunning });
        await StartAsync(Process());

        (await Process().RunAsync(CancellationToken.None)).Should().Be(Now + ConnectorResetRun.RetryDelay);

        var waiting = await LatestAsync();
        waiting.IsRunning.Should().BeTrue();
        waiting.Outcomes.Select(o => o.Outcome).Should().Equal(RecorrectOutcomeKind.Waiting, RecorrectOutcomeKind.Resynced);

        On("glooko", new SyncResult { Success = true });
        (await Process().RunAsync(CancellationToken.None)).Should().BeNull();
        (await LatestAsync()).Outcomes.Should().OnlyContain(o => o.Outcome == RecorrectOutcomeKind.Resynced);
        _synced.Select(s => s.Connector).Should().Equal("glooko", "tandem", "glooko");
    }

    [Fact]
    public async Task AConnectorThatFails_IsReportedAsFailed_AndTheNextStillRuns()
    {
        On("glooko", new SyncResult { Success = false });

        (await RunToEndAsync()).Outcomes.Select(o => o.Outcome).Should().Equal(
            RecorrectOutcomeKind.Failed, RecorrectOutcomeKind.Resynced);
    }

    [Fact]
    public async Task AConnectorThatIsNotSetUp_IsReportedAsThat()
    {
        On("glooko", new SyncResult { Reason = ConnectorSyncReason.NotSetUp });

        (await RunToEndAsync()).Outcomes.Select(o => o.Outcome).Should().Equal(
            RecorrectOutcomeKind.NotSetUp, RecorrectOutcomeKind.Resynced);
    }

    [Fact]
    public async Task AReimportThatDidNotReachEveryStoredRecord_IsReportedWithTheDateItReached()
    {
        var reached = new DateTimeOffset(2025, 3, 4, 5, 6, 0, TimeSpan.Zero);
        On("glooko", new SyncResult { Reason = ConnectorSyncReason.ReimportCutShort, UnreadBefore = reached });
        On("tandem", new SyncResult { Reason = ConnectorSyncReason.ReimportCutShort });

        (await RunToEndAsync()).Outcomes.Should().Equal(
            new RecorrectOutcome("glooko", "Glooko", RecorrectOutcomeKind.CutShort, reached),
            new RecorrectOutcome("tandem", "Tandem Source", RecorrectOutcomeKind.CutShort));
    }

    [Theory]
    [InlineData(ConnectorSyncReason.RequestRefused)]
    [InlineData(null)]
    public async Task AReimportThatEndedForAnotherReason_GivesNoDate(ConnectorSyncReason? reason)
    {
        On("glooko", new SyncResult { Reason = reason, UnreadBefore = new DateTimeOffset(2025, 3, 4, 5, 6, 0, TimeSpan.Zero) });

        (await RunToEndAsync()).Outcomes[0].Should().Be(new RecorrectOutcome("glooko", "Glooko", RecorrectOutcomeKind.Failed));
    }

    [Fact]
    public async Task TheOutcome_SaysHowManyRecordsOfEachConnectorCouldNotBeRead()
    {
        On("glooko", new SyncResult { Success = true, ItemsUnreadable = 3 });

        (await RunToEndAsync()).Outcomes.Select(o => (o.ConnectorId, o.Unreadable)).Should().Equal(("glooko", 3), ("tandem", 0));
    }

    [Fact]
    public async Task TheOutcome_SaysHowManyDosesKeepTheirTime_WithoutTheOnesTheReimportMoved()
    {
        On("glooko", new SyncResult { Success = true, ItemsUnreadable = 1, DosesUnreadable = 5, DosesRedated = 2 });
        On("tandem", new SyncResult { Success = true, DosesUnreadable = 4, DosesRedated = 4 });

        (await RunToEndAsync()).Outcomes.Select(o => (o.Unreadable, o.UnreadableDoses)).Should().Equal((1, 3), (0, 0));
    }

    [Fact]
    public async Task AChangeToTheHistoryAfterAConnectorStarted_IsSaid_UntilTheNextReimport()
    {
        _history.Add(Entry(DateTime.MinValue, "Europe/Paris"));
        await StartAsync(Process());
        _history.Add(Entry(new DateTime(2026, 10, 1), "Asia/Tokyo"));
        (await LatestAsync()).HistoryChanged.Should().BeFalse("no connector has read the old one");

        await Process().RunAsync(CancellationToken.None);
        (await LatestAsync()).HistoryChanged.Should().BeFalse();
        _history.RemoveAt(1);
        (await LatestAsync()).HistoryChanged.Should().BeTrue();

        _clock.Advance(TimeSpan.FromMinutes(1));
        (await RunToEndAsync()).HistoryChanged.Should().BeFalse();
    }

    [Fact]
    public async Task AChangeThatIsUndone_IsStillSaid_WhenAConnectorReadIt()
    {
        _history.Add(Entry(DateTime.MinValue, "Europe/Paris"));
        var whileGlookoRan = false;
        _answers["glooko"] = async _ =>
        {
            _history.Add(Entry(new DateTime(2026, 11, 1), "Asia/Tokyo"));
            whileGlookoRan = (await LatestAsync()).HistoryChanged;
            return new SyncResult { Success = true };
        };
        _answers["tandem"] = _ =>
        {
            _history.RemoveAt(1);
            return Task.FromResult(new SyncResult { Success = true });
        };

        var ended = await RunToEndAsync();

        whileGlookoRan.Should().BeTrue();
        ended.HistoryChanged.Should().BeTrue("Tandem Source was read with the entry that is gone");
    }

    [Fact]
    public async Task TheOriginASyncAddsToAnEmptyHistory_IsNoChange_ButAnEntryOfThePersonIs()
    {
        await RunToEndAsync();

        _history.Add(Entry(DateTime.MinValue, "Europe/Paris"));
        (await LatestAsync()).HistoryChanged.Should().BeFalse();

        _history.Add(Entry(new DateTime(2026, 11, 1), "Asia/Tokyo"));
        (await LatestAsync()).HistoryChanged.Should().BeTrue();
    }

    private static TimezoneTimelineEntry Entry(DateTime from, string zone) =>
        new() { Id = Guid.CreateVersion7(), EffectiveFrom = from, Timezone = zone };

    [Fact]
    public async Task ADefectInTheRun_EndsTheReimport_AndNoConnectorIsLeftWaiting()
    {
        _answers["glooko"] = _ => throw new NullReferenceException();

        var ended = await RunToEndAsync();

        ended.IsRunning.Should().BeFalse();
        ended.Outcomes.Should().OnlyContain(o => o.Outcome == RecorrectOutcomeKind.Failed);
    }

    [Fact]
    public async Task ARunTheHostStops_LeavesTheReimportLive_ForTheNextProcess()
    {
        _answers["tandem"] = async ct =>
        {
            _host.StopApplication();
            await Task.Delay(Timeout.Infinite, ct);
            return new SyncResult();
        };
        await StartAsync(Process());

        (await Process().RunAsync(CancellationToken.None)).Should().Be(Now + ConnectorResetRun.RetryDelay);

        var stopped = await LatestAsync();
        stopped.IsRunning.Should().BeTrue();
        stopped.Outcomes.Select(o => o.Outcome).Should().Equal(RecorrectOutcomeKind.Resynced, RecorrectOutcomeKind.Waiting);
        (await Process().RunAsync(CancellationToken.None)).Should().Be(Now + ConnectorResetRun.RetryDelay);
        _synced.Should().HaveCount(2, "a process that stops starts no run");
    }

    [Fact]
    public async Task ATenant_ReadsAndRunsOnlyItsOwn()
    {
        await StartAsync(Process());
        var other = Process(Guid.CreateVersion7());

        (await other.GetLatestAsync(CancellationToken.None)).Should().BeEquivalentTo(new Recorrection(false, null, []));
        (await other.RunAsync(CancellationToken.None)).Should().BeNull();
        _synced.Should().BeEmpty();
    }

    [Fact]
    public async Task AResetOfTheTenant_IsNoReimport()
    {
        await _records.StartAsync(
            new ConnectorResetJobRecord(
                Guid.CreateVersion7(), _tenantId, "home", nameof(ConnectorResetJobState.Pending), Now.UtcDateTime,
                null, null, null, 0, 0, "[]", "{}"),
            ConnectorCursorResetJobService.RunJobName, CancellationToken.None);

        (await LatestAsync()).StartedAt.Should().BeNull();
        (await StartAsync(Process())).Outcomes.Should().HaveCount(2);
        (await _records.OldestLiveAsync(_tenantId, CancellationToken.None))!.RecorrectionJson.Should().BeNull(
            "a reset's run would clear the cursors of a re-import");
    }

    [Fact]
    public async Task AConnectorThisInstanceCannotRun_IsLeftOut()
    {
        _canSync = id => id == "tandem";

        (await Process().ListConnectorsAsync(CancellationToken.None)).Select(c => c.ConnectorId).Should().Equal("tandem");
        (await RunToEndAsync()).Outcomes.Select(o => o.ConnectorId).Should().Equal("tandem");
        _synced.Select(s => s.Connector).Should().Equal("tandem");
    }

    [Fact]
    public void TheOutcomeIsAStringOnTheWire()
    {
        System.Text.Json.JsonSerializer.Serialize(new RecorrectOutcome("glooko", "Glooko", RecorrectOutcomeKind.Waiting))
            .Should().Contain("\"Outcome\":\"Waiting\"");
    }
}
