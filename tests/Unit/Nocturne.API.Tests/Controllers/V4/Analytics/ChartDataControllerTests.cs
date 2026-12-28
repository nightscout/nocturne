using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Nocturne.API.Services.ChartData;
using Nocturne.API.Extensions;
using Nocturne.Core.Models.Authorization;
using Nocturne.API.Controllers.V4.Analytics;
using Nocturne.API.Controllers.V4.Base;
using Nocturne.Core.Contracts.Analytics;
using Nocturne.Core.Models;

namespace Nocturne.API.Tests.Controllers.V4.Analytics;

public class ChartDataControllerTests
{
    private const long Start = 1_767_225_600_000;
    private const long AtCap = Start + V4ReadLimits.MaxDateSpanDays * TimeSpan.MillisecondsPerDay;

    private readonly Mock<IChartDataService> _service = new();
    private readonly Mock<IChartNotes> _notes = new();
    private readonly ChartDataController _controller;

    public ChartDataControllerTests()
    {
        _service
            .Setup(s => s.GetDashboardChartDataAsync(
                It.IsAny<long>(), It.IsAny<long>(), It.IsAny<int>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new DashboardChartData());
        _service
            .Setup(s => s.GetBasalSeriesWithAxisAsync(It.IsAny<long>(), It.IsAny<long>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BasalSeriesResponse());
        _service
            .Setup(s => s.GetBasalDeliverySpansAsync(It.IsAny<long>(), It.IsAny<long>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);

        _controller = new ChartDataController(_service.Object, _notes.Object)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() },
        };
    }

    [Fact]
    public async Task GetDashboardChartData_over_the_cap_returns_bad_request_without_computing()
    {
        var result = await _controller.GetDashboardChartData(Start, AtCap + 1);

        OverCapDetail(result.Result).Should().Be($"Date range must not exceed {V4ReadLimits.MaxDateSpanDays} days.");
        _service.Verify(
            s => s.GetDashboardChartDataAsync(
                It.IsAny<long>(), It.IsAny<long>(), It.IsAny<int>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task GetBasalSeries_without_the_devices_scope_serves_no_series_that_only_shows_a_pump()
    {
        _service
            .Setup(s => s.GetBasalSeriesWithAxisAsync(It.IsAny<long>(), It.IsAny<long>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BasalSeriesResponse { Points = [new BasalPoint { Timestamp = Start }] });

        var result = await _controller.GetBasalSeries(Start, AtCap);

        result.Result.Should().BeOfType<OkObjectResult>().Which.Value.Should().BeOfType<BasalSeriesResponse>()
            .Which.Points.Should().BeEmpty();
    }

    [Theory]
    [InlineData(AuthType.SessionCookie, false, Scope.TreatmentsRead, true)]
    [InlineData(AuthType.SessionCookie, false, Scope.GlucoseRead, false)]
    [InlineData(AuthType.Guest, false, Scope.TreatmentsRead, false)]
    [InlineData(null, true, Scope.TreatmentsRead, false)]
    public async Task Only_a_member_who_reads_treatments_gets_the_notes(AuthType? auth, bool share, string scope, bool served)
    {
        _notes.Setup(n => n.ReadAsync(Start, AtCap, It.IsAny<CancellationToken>()))
            .ReturnsAsync([new ChartNoteDto { Text = "stressed" }]);
        var context = _controller.HttpContext;
        context.SetAuthContext(auth is { } type
            ? new AuthContext { IsAuthenticated = true, AuthType = type, SubjectId = Guid.NewGuid() }
            : new AuthContext { IsAuthenticated = false });
        context.Items["GrantedScopes"] = new HashSet<string> { scope };
        if (share)
            context.SetShareAccess();

        var result = await _controller.GetDashboardChartData(Start, AtCap);

        result.Result.Should().BeOfType<OkObjectResult>().Which.Value.Should().BeOfType<DashboardChartData>()
            .Which.Notes.Should().HaveCount(served ? 1 : 0);
        _notes.Verify(
            n => n.ReadAsync(It.IsAny<long>(), It.IsAny<long>(), It.IsAny<CancellationToken>()),
            served ? Times.Once : Times.Never);
    }

    [Fact]
    public async Task GetDashboardChartData_at_the_cap_is_accepted()
    {
        var result = await _controller.GetDashboardChartData(Start, AtCap);

        result.Result.Should().BeOfType<OkObjectResult>();
    }

    [Theory]
    [InlineData(0, true)]
    [InlineData(1, false)]
    public async Task GetDashboardChartData_takes_a_fine_interval_up_to_the_most_steps(int stepsOver, bool accepted)
    {
        var end = Start + (AnalyticsIntervalBounds.MaxSteps + stepsOver) * TimeSpan.MillisecondsPerMinute;

        var result = await _controller.GetDashboardChartData(Start, end, intervalMinutes: 1);

        if (accepted)
            result.Result.Should().BeOfType<OkObjectResult>();
        else
            result.Result.Should().BeOfType<ObjectResult>().Which.StatusCode.Should().Be(StatusCodes.Status400BadRequest);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task GetDashboardChartData_forwards_includeHealthSeries(bool includeHealthSeries)
    {
        await _controller.GetDashboardChartData(Start, Start + 1, includeHealthSeries: includeHealthSeries);

        _service.Verify(
            s => s.GetDashboardChartDataAsync(
                Start, Start + 1, 5, includeHealthSeries, It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task GetDashboardChartData_includes_health_series_by_default()
    {
        await _controller.GetDashboardChartData(Start, Start + 1);

        _service.Verify(
            s => s.GetDashboardChartDataAsync(
                It.IsAny<long>(), It.IsAny<long>(), It.IsAny<int>(), true, It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task GetBasalSeries_over_the_cap_returns_bad_request_without_computing()
    {
        var result = await _controller.GetBasalSeries(Start, AtCap + 1);

        OverCapDetail(result.Result).Should().Be($"Date range must not exceed {V4ReadLimits.MaxDateSpanDays} days.");
        _service.Verify(
            s => s.GetBasalSeriesWithAxisAsync(It.IsAny<long>(), It.IsAny<long>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task GetBasalSeries_at_the_cap_is_accepted()
    {
        var result = await _controller.GetBasalSeries(Start, AtCap);

        result.Result.Should().BeOfType<OkObjectResult>();
    }

    [Fact]
    public async Task GetBasalDeliverySpans_over_the_cap_returns_bad_request_without_computing()
    {
        var result = await _controller.GetBasalDeliverySpans(Start, AtCap + 1);

        OverCapDetail(result.Result).Should().Be($"Date range must not exceed {V4ReadLimits.MaxDateSpanDays} days.");
        _service.Verify(
            s => s.GetBasalDeliverySpansAsync(It.IsAny<long>(), It.IsAny<long>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task GetBasalDeliverySpans_at_the_cap_is_accepted()
    {
        var result = await _controller.GetBasalDeliverySpans(Start, AtCap);

        result.Result.Should().BeOfType<OkObjectResult>();
    }

    private static string? OverCapDetail(ActionResult? result)
    {
        var objectResult = result.Should().BeOfType<ObjectResult>().Subject;
        objectResult.StatusCode.Should().Be(400);
        return objectResult.Value.Should().BeOfType<ProblemDetails>().Subject.Detail;
    }
}
