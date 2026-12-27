using FluentAssertions;
using Microsoft.AspNetCore.Mvc;
using Moq;
using Nocturne.API.Controllers.V4;
using Nocturne.API.Models;
using Nocturne.API.Services.Connectors;
using Nocturne.Core.Contracts.Timezones;
using Nocturne.Core.Models.Services;
using Xunit;

namespace Nocturne.API.Tests.Controllers.V4;

public class TimezoneTimelineControllerRecorrectTests
{
    private static readonly DateTime From = new(2026, 6, 17, 0, 0, 0, DateTimeKind.Utc);

    private readonly Mock<ITimezoneRecorrectionService> _recorrections = new();

    private TimezoneTimelineController Controller => new(Mock.Of<ITimezoneTimelineService>(), _recorrections.Object);

    [Fact]
    public async Task GetConnectors_NamesEachListedConnector_AndWhereItLeavesData()
    {
        _recorrections.Setup(r => r.ListConnectorsAsync(It.IsAny<CancellationToken>())).ReturnsAsync(
        [
            new ConnectorTimelineReader("glooko", "Glooko", From),
            new ConnectorTimelineReader("myfitnesspal", "MyFitnessPal", DateTime.UnixEpoch),
        ]);

        var result = await Controller.GetConnectors(CancellationToken.None);

        ((OkObjectResult)result.Result!).Value.Should().BeEquivalentTo(new[]
        {
            new TimelineConnector("glooko", "Glooko", From),
            new TimelineConnector("myfitnesspal", "MyFitnessPal", null),
        });
    }

    [Fact]
    public async Task Recorrect_StartsFromTheBoundOfTheRequest_AndAnswersWhatIsRunning()
    {
        var running = new Recorrection(true, From, [new RecorrectOutcome("glooko", "Glooko", RecorrectOutcomeKind.Waiting)]);
        _recorrections.Setup(r => r.StartAsync(From, It.IsAny<CancellationToken>())).ReturnsAsync(running);

        var result = await Controller.Recorrect(new RecorrectRequest(From), CancellationToken.None);

        ((OkObjectResult)result.Result!).Value.Should().BeSameAs(running);
    }

    [Fact]
    public async Task GetRecorrection_AnswersTheLatest()
    {
        var latest = new Recorrection(false, From, [new RecorrectOutcome("glooko", "Glooko", RecorrectOutcomeKind.Resynced)]);
        _recorrections.Setup(r => r.GetLatestAsync(It.IsAny<CancellationToken>())).ReturnsAsync(latest);

        var result = await Controller.GetRecorrection(CancellationToken.None);

        ((OkObjectResult)result.Result!).Value.Should().BeSameAs(latest);
    }
}
