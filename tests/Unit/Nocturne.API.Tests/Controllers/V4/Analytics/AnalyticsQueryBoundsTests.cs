using System.Net;
using FluentAssertions;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.API.Controllers.V4.Analytics;
using Nocturne.API.Tests.TestDoubles;
using Nocturne.Core.Contracts.Analytics;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Widget;
using Xunit;

namespace Nocturne.API.Tests.Controllers.V4.Analytics;

/// <summary>
/// The query integers that size an analytics read are refused out of range by MVC validation, with
/// a 400 that names the parameter, before the read runs. Each case goes through the real pipeline.
/// </summary>
public class AnalyticsQueryBoundsTests
{
    private const long Start = 1_767_225_600_000;

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(AnalyticsIntervalBounds.MaxMinutes + 1)]
    [InlineData(int.MaxValue)]
    public async Task ChartDataIntervalMinutes_OutOfRange_IsRefusedNamingTheParameter(int interval)
    {
        var service = new Mock<IChartDataService>(MockBehavior.Strict);
        using var host = ControllerPipelineHost.For(new ChartDataController(service.Object));

        var response = await host.GetTestClient().GetAsync(
            $"/api/v4/chartdata/dashboard?startTime={Start}&endTime={Start + 3_600_000}&intervalMinutes={interval}");

        await ProblemBody.AssertRefusedAsync(response, "intervalMinutes");
        service.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData(AnalyticsIntervalBounds.MinMinutes)]
    [InlineData(AnalyticsIntervalBounds.MaxMinutes)]
    public async Task ChartDataIntervalMinutes_AtItsBound_ReachesTheService(int interval)
    {
        var service = new Mock<IChartDataService>();
        service
            .Setup(s => s.GetDashboardChartDataAsync(
                It.IsAny<long>(), It.IsAny<long>(), interval, It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new DashboardChartData());
        using var host = ControllerPipelineHost.For(new ChartDataController(service.Object));

        var response = await host.GetTestClient().GetAsync(
            $"/api/v4/chartdata/dashboard?startTime={Start}&endTime={Start + 3_600_000}&intervalMinutes={interval}");

        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(SummaryController.MaxHours + 1)]
    [InlineData(int.MaxValue)]
    public async Task SummaryHours_OutOfRange_IsRefusedNamingTheParameter(int hours)
    {
        var service = new Mock<IWidgetSummaryService>(MockBehavior.Strict);
        using var host = ControllerPipelineHost.For(new SummaryController(service.Object, NullLogger<SummaryController>.Instance));

        var response = await host.GetTestClient().GetAsync($"/api/v4/summary?hours={hours}");

        await ProblemBody.AssertRefusedAsync(response, "hours");
        service.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData(0)]
    [InlineData(3)]
    [InlineData(SummaryController.MaxHours)]
    public async Task SummaryHours_InRange_ReachesTheService(int hours)
    {
        var service = new Mock<IWidgetSummaryService>();
        service
            .Setup(s => s.GetSummaryAsync(hours, false, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new V4SummaryResponse());
        using var host = ControllerPipelineHost.For(new SummaryController(service.Object, NullLogger<SummaryController>.Instance));

        var response = await host.GetTestClient().GetAsync($"/api/v4/summary?hours={hours}");

        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        service.Verify(s => s.GetSummaryAsync(hours, false, It.IsAny<CancellationToken>()), Times.Once);
    }

}
