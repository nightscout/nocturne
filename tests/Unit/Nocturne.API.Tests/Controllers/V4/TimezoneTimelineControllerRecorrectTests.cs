using FluentAssertions;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.API.Controllers.V4;
using Nocturne.API.Services.Connectors;
using Nocturne.Connectors.Core.Models;
using Nocturne.Core.Contracts.Connectors;
using Nocturne.Core.Contracts.Timezones;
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
        IReadOnlyList<ConnectorTimelineReader> readers, Func<string, SyncResult>? answer = null)
    {
        var captured = new Dictionary<string, SyncRequest>();
        var sync = new Mock<IConnectorSyncService>();
        sync.Setup(s => s.TriggerSyncAsync(It.IsAny<string>(), It.IsAny<SyncRequest>(), It.IsAny<CancellationToken>()))
            .Returns((string id, SyncRequest r, CancellationToken _) =>
            {
                captured[id] = r;
                return Task.FromResult((answer ?? (_ => new SyncResult { Success = true }))(id));
            });
        var configuration = new Mock<IConnectorConfigurationService>();
        configuration.Setup(c => c.GetTimelineReadersAsync(It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(readers);
        return (new TimezoneTimelineController(
            Mock.Of<ITimezoneTimelineService>(), sync.Object, configuration.Object,
            NullLogger<TimezoneTimelineController>.Instance), captured);
    }

    private static IReadOnlyList<RecorrectOutcome> Outcomes(ActionResult<IReadOnlyList<RecorrectOutcome>> result) =>
        ((OkObjectResult)result.Result!).Value.Should().BeAssignableTo<IReadOnlyList<RecorrectOutcome>>().Subject;

    [Fact]
    public async Task Recorrect_ReSyncsEachListedConnectorFromItsOwnStart()
    {
        var (controller, captured) = Controller(Both);

        var outcomes = Outcomes(await controller.Recorrect(new RecorrectRequest(null), CancellationToken.None));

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
    public async Task GetConnectors_NamesEachListedConnector()
    {
        var (controller, _) = Controller(Both);

        var result = await controller.GetConnectors(CancellationToken.None);

        ((OkObjectResult)result.Result!).Value.Should().BeEquivalentTo(new[]
        {
            new TimelineConnector("glooko", "Glooko"),
            new TimelineConnector("tandem", "Tandem Source"),
        });
    }
}
