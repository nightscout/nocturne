using FluentAssertions;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.API.Controllers.V4;
using Nocturne.API.Services.Connectors;
using Nocturne.Connectors.Core.Models;
using Nocturne.Core.Contracts.Connectors;
using Nocturne.Core.Contracts.Timezones;
using Nocturne.Core.Models.Connectors;
using Nocturne.Core.Models.Services;
using Xunit;

namespace Nocturne.API.Tests.Controllers.V4;

/// <summary>A re-correction re-pulls a bounded window from every connector that reads the timeline, each from its own start.</summary>
public class TimezoneTimelineControllerRecorrectTests
{
    private static readonly DateTime GlookoFrom = new(2026, 6, 17, 0, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime TandemFrom = new(2026, 6, 20, 0, 0, 0, DateTimeKind.Utc);

    private static readonly ConnectorTimelineReader[] Both =
    [
        new("glooko", "Glooko", GlookoFrom),
        new("tandem", "Tandem Source", TandemFrom),
    ];

    private static (TimezoneTimelineController Controller, Dictionary<string, SyncRequest> Captured) Controller(
        IReadOnlyList<ConnectorTimelineReader> readers, Func<string, SyncResult>? answer = null,
        Func<string, bool>? canSync = null, ILogger<TimezoneTimelineController>? logger = null)
    {
        var captured = new Dictionary<string, SyncRequest>();
        var sync = new Mock<IConnectorSyncService>();
        sync.Setup(s => s.TriggerSyncAsync(It.IsAny<string>(), It.IsAny<SyncRequest>(), It.IsAny<CancellationToken>()))
            .Returns((string id, SyncRequest r, CancellationToken _) =>
            {
                captured[id] = r;
                return Task.FromResult((answer ?? (_ => new SyncResult { Success = true }))(id));
            });
        sync.Setup(s => s.CanSync(It.IsAny<string>())).Returns((string id) => canSync?.Invoke(id) ?? true);
        var configuration = new Mock<IConnectorConfigurationService>();
        configuration.Setup(c => c.GetTimelineReadersAsync(It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(readers);
        return (new TimezoneTimelineController(
            Mock.Of<ITimezoneTimelineService>(), sync.Object, configuration.Object,
            logger ?? NullLogger<TimezoneTimelineController>.Instance), captured);
    }

    private static IReadOnlyList<RecorrectOutcome> Outcomes(ActionResult<IReadOnlyList<RecorrectOutcome>> result) =>
        ((OkObjectResult)result.Result!).Value.Should().BeAssignableTo<IReadOnlyList<RecorrectOutcome>>().Subject;

    [Fact]
    public async Task Recorrect_ReSyncsEachListedConnectorFromItsOwnStart()
    {
        var (controller, captured) = Controller(Both);

        var outcomes = Outcomes(await controller.Recorrect(new RecorrectRequest(null), CancellationToken.None));

        captured.Values.Should().OnlyContain(r => r.IsRecorrection);
        captured["glooko"].From.Should().Be(GlookoFrom);
        captured["tandem"].From.Should().Be(TandemFrom);
        captured.Values.Should().OnlyContain(r => r.To != null && r.DataTypes.Count == 0);
        outcomes.Should().Equal(
            new RecorrectOutcome("glooko", RecorrectOutcomeKind.Resynced),
            new RecorrectOutcome("tandem", RecorrectOutcomeKind.Resynced));
    }

    [Fact]
    public async Task Recorrect_WithALowerBound_KeepsItForEveryConnector()
    {
        var from = new DateTime(2026, 9, 1, 0, 0, 0, DateTimeKind.Utc);
        var (controller, captured) = Controller(Both);

        await controller.Recorrect(new RecorrectRequest(from), CancellationToken.None);

        captured.Values.Should().OnlyContain(r => r.From == from);
        captured.Should().HaveCount(2);
    }

    [Fact]
    public async Task Recorrect_WhenOneIsAlreadyRunning_ReportsItAndStillSyncsTheOther()
    {
        var (controller, captured) = Controller(
            Both, id => id == "glooko" ? new SyncResult { AlreadyRunning = true } : new SyncResult { Success = true });

        var outcomes = Outcomes(await controller.Recorrect(new RecorrectRequest(null), CancellationToken.None));

        captured.Keys.Should().BeEquivalentTo("glooko", "tandem");
        outcomes.Should().Equal(
            new RecorrectOutcome("glooko", RecorrectOutcomeKind.AlreadyRunning),
            new RecorrectOutcome("tandem", RecorrectOutcomeKind.Resynced));
    }

    [Fact]
    public async Task Recorrect_WhenASyncFails_ReportsItAsFailed()
    {
        var (controller, _) = Controller(Both, id => new SyncResult { Success = id == "tandem" });

        var outcomes = Outcomes(await controller.Recorrect(new RecorrectRequest(null), CancellationToken.None));

        outcomes.Select(o => o.Outcome).Should().Equal(RecorrectOutcomeKind.Failed, RecorrectOutcomeKind.Resynced);
    }

    [Fact]
    public async Task Recorrect_WithNoListedConnector_AnswersAnEmptyListAndSyncsNothing()
    {
        var (controller, captured) = Controller([]);

        var outcomes = Outcomes(await controller.Recorrect(new RecorrectRequest(null), CancellationToken.None));

        outcomes.Should().BeEmpty();
        captured.Should().BeEmpty();
    }

    [Fact]
    public async Task Recorrect_ForAConnectorThatIsNotSetUp_ReportsThat()
    {
        var (controller, _) = Controller(
            Both, id => id == "glooko"
                ? new SyncResult { Reason = ConnectorSyncReason.NotSetUp }
                : new SyncResult { Success = true });

        var outcomes = Outcomes(await controller.Recorrect(new RecorrectRequest(null), CancellationToken.None));

        outcomes.Select(o => o.Outcome).Should().Equal(RecorrectOutcomeKind.NotSetUp, RecorrectOutcomeKind.Resynced);
    }

    [Fact]
    public async Task Recorrect_ThatDidNotReachEveryStoredRecord_ReportsThatAndTheDateItReached()
    {
        var reached = new DateTimeOffset(2025, 3, 4, 5, 6, 0, TimeSpan.Zero);
        var (controller, _) = Controller(
            Both, id => new SyncResult
            {
                Reason = ConnectorSyncReason.ReimportCutShort,
                UnreadBefore = id == "glooko" ? reached : null,
            });

        var outcomes = Outcomes(await controller.Recorrect(new RecorrectRequest(null), CancellationToken.None));

        outcomes.Should().Equal(
            new RecorrectOutcome("glooko", RecorrectOutcomeKind.CutShort, reached),
            new RecorrectOutcome("tandem", RecorrectOutcomeKind.CutShort));
    }

    [Theory]
    [InlineData(ConnectorSyncReason.RequestRefused)]
    [InlineData(null)]
    public async Task Recorrect_ThatEndedForAnotherReason_GivesNoDate(ConnectorSyncReason? reason)
    {
        var (controller, _) = Controller(
            Both, _ => new SyncResult { Reason = reason, UnreadBefore = new DateTimeOffset(2025, 3, 4, 5, 6, 0, TimeSpan.Zero) });

        var outcomes = Outcomes(await controller.Recorrect(new RecorrectRequest(null), CancellationToken.None));

        outcomes.Should().OnlyContain(o => o.Outcome == RecorrectOutcomeKind.Failed && o.UnreadBefore == null);
    }

    [Fact]
    public async Task Recorrect_SaysHowManyRecordsOfEachConnectorCouldNotBeRead()
    {
        var (controller, _) = Controller(
            Both, id => new SyncResult { Success = true, ItemsUnreadable = id == "glooko" ? 3 : 0 });

        var outcomes = Outcomes(await controller.Recorrect(new RecorrectRequest(null), CancellationToken.None));

        outcomes.Select(o => (o.ConnectorId, o.Unreadable)).Should().Equal(("glooko", 3), ("tandem", 0));
    }

    [Fact]
    public async Task Recorrect_LeavesOutAConnectorThisInstanceCannotRun()
    {
        var (controller, captured) = Controller(Both, canSync: id => id == "tandem");

        var outcomes = Outcomes(await controller.Recorrect(new RecorrectRequest(null), CancellationToken.None));

        captured.Keys.Should().Equal("tandem");
        outcomes.Select(o => o.ConnectorId).Should().Equal("tandem");
    }

    [Fact]
    public async Task GetConnectors_LeavesOutAConnectorThisInstanceCannotRun()
    {
        var (controller, _) = Controller(Both, canSync: id => id == "glooko");

        var result = await controller.GetConnectors(CancellationToken.None);

        ((OkObjectResult)result.Result!).Value.Should().BeEquivalentTo(new[] { new TimelineConnector("glooko", "Glooko", GlookoFrom) });
    }

    [Fact]
    public async Task Recorrect_LogsEachConnectorAndItsStart()
    {
        var logger = new CapturingLogger();
        var (controller, _) = Controller(Both, logger: logger);

        await controller.Recorrect(new RecorrectRequest(null), CancellationToken.None);

        logger.Messages.Should().Equal(
            "Timezone re-correction requested: re-syncing glooko from 2026-06-17T00:00:00.0000000Z to now",
            "Timezone re-correction requested: re-syncing tandem from 2026-06-20T00:00:00.0000000Z to now");
    }

    [Fact]
    public void TheOutcomeIsAStringOnTheWire()
    {
        System.Text.Json.JsonSerializer.Serialize(new RecorrectOutcome("glooko", RecorrectOutcomeKind.AlreadyRunning))
            .Should().Be("{\"ConnectorId\":\"glooko\",\"Outcome\":\"AlreadyRunning\",\"UnreadBefore\":null,\"Unreadable\":0}");
    }

    private sealed class CapturingLogger : ILogger<TimezoneTimelineController>
    {
        public List<string> Messages { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Messages.Add(formatter(state, exception));
    }

    [Fact]
    public async Task GetConnectors_NamesEachListedConnector()
    {
        var (controller, _) = Controller(Both);

        var result = await controller.GetConnectors(CancellationToken.None);

        ((OkObjectResult)result.Result!).Value.Should().BeEquivalentTo(new[]
        {
            new TimelineConnector("glooko", "Glooko", GlookoFrom),
            new TimelineConnector("tandem", "Tandem Source", TandemFrom),
        });
    }

    [Fact]
    public async Task GetConnectors_GivesNoStartForAConnectorThatCoversAllItsStoredData()
    {
        var (controller, _) = Controller([new("myfitnesspal", "MyFitnessPal", DateTime.UnixEpoch)]);

        var result = await controller.GetConnectors(CancellationToken.None);

        ((OkObjectResult)result.Result!).Value.Should().BeEquivalentTo(new[] { new TimelineConnector("myfitnesspal", "MyFitnessPal", null) });
    }
}
