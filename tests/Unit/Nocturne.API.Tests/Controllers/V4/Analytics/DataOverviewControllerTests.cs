using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Moq;
using Nocturne.API.Controllers.V4.Analytics;
using Nocturne.API.Tests.TestDoubles;
using Nocturne.Core.Contracts.Analytics;
using Nocturne.Core.Models.Services;

namespace Nocturne.API.Tests.Controllers.V4.Analytics;

public class DataOverviewControllerTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task YearSummary_PartialFailureIsNotCached(bool dailyFails)
    {
        var service = new Mock<IDataOverviewService>();
        service.Setup(source => source.GetYearSummaryAsync(2024, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new YearSummaryResponse
            {
                DailySummary = dailyFails ? null : new DailySummaryResponse(),
                GriTimeline = dailyFails ? new GriTimelineResponse() : null,
            });
        var controller = new DataOverviewController(service.Object)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() },
        };

        var result = await controller.GetYearSummary(2024);

        result.Result.Should().BeOfType<OkObjectResult>();
        controller.Response.Headers.CacheControl.ToString().Should().Be("no-store");
    }

    private const string YearRangeDetail = "Year must be between 1970 and 2100";

    private static DataOverviewController ControllerOver(IDataOverviewService service) =>
        new(service)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() },
            ProblemDetailsFactory = new EchoingProblemDetailsFactory(),
        };

    private static void ShouldBeYearRangeProblem(IActionResult? result) =>
        result.Should().BeOfType<ObjectResult>()
            .Which.Value.Should().BeOfType<ProblemDetails>()
            .Which.Should().Match<ProblemDetails>(p => p.Status == 400 && p.Detail == YearRangeDetail);

    [Theory]
    [InlineData(1969)]
    [InlineData(2101)]
    public async Task EveryYearEndpoint_AnswersAnOutOfRangeYearWithTheSameProblem(int year)
    {
        var controller = ControllerOver(new Mock<IDataOverviewService>(MockBehavior.Strict).Object);

        ShouldBeYearRangeProblem((await controller.GetYearSummary(year)).Result);
        ShouldBeYearRangeProblem((await controller.GetDailySummary(year)).Result);
        ShouldBeYearRangeProblem((await controller.GetGriTimeline(year)).Result);
        ShouldBeYearRangeProblem((await controller.GetEHbA1cTimeline(year)).Result);
    }

    [Theory]
    [InlineData(1970)]
    [InlineData(2100)]
    public async Task EveryYearEndpoint_ReadsTheEdgesOfTheRange(int year)
    {
        var service = new Mock<IDataOverviewService>();
        service.Setup(s => s.GetYearSummaryAsync(year, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new YearSummaryResponse());
        service.Setup(s => s.GetDailySummaryAsync(year, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new DailySummaryResponse());
        service.Setup(s => s.GetGriTimelineAsync(year, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new GriTimelineResponse());
        service.Setup(s => s.GetEHbA1cTimelineAsync(year, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new EHbA1cTimelineResponse());
        var controller = ControllerOver(service.Object);

        (await controller.GetYearSummary(year)).Result.Should().BeOfType<OkObjectResult>();
        (await controller.GetDailySummary(year)).Result.Should().BeOfType<OkObjectResult>();
        (await controller.GetGriTimeline(year)).Result.Should().BeOfType<OkObjectResult>();
        (await controller.GetEHbA1cTimeline(year)).Result.Should().BeOfType<OkObjectResult>();
    }
}
