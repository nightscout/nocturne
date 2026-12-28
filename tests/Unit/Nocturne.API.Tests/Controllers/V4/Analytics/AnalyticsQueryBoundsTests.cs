using System.Net;
using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.API.Services.ChartData;
using Nocturne.API.Controllers.V1;
using Nocturne.API.Controllers.V4.Analytics;
using Nocturne.API.Services.Analytics;
using Nocturne.API.Tests.TestDoubles;
using Nocturne.Core.Clinical.Statistics;
using Nocturne.Core.Clinical.Treatments;
using Nocturne.Core.Contracts.Analytics;
using Nocturne.Core.Contracts.Auth;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.Glucose;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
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
        using var host = ControllerPipelineHost.For(new ChartDataController(service.Object, Mock.Of<IChartNotes>()));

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
        using var host = ControllerPipelineHost.For(new ChartDataController(service.Object, Mock.Of<IChartNotes>()));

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
            .Setup(s => s.GetSummaryAsync(hours, false, It.IsAny<SummaryAlarmViewer?>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new V4SummaryResponse());
        using var host = ControllerPipelineHost.For(new SummaryController(service.Object, NullLogger<SummaryController>.Instance));

        var response = await host.GetTestClient().GetAsync($"/api/v4/summary?hours={hours}");

        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        service.Verify(s => s.GetSummaryAsync(hours, false, It.IsAny<SummaryAlarmViewer?>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    private const string TreatmentLogRange = "from=2026-01-01T00:00:00Z&to=2026-01-02T00:00:00Z";

    private static IStateSpanService StateSpans(MockBehavior behavior)
    {
        var spans = new Mock<IStateSpanService>(behavior);
        if (behavior == MockBehavior.Loose)
            spans.Setup(s => s.GetTemporaryTargetRunsAsync(
                    It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync([]);
        return spans.Object;
    }

    private static TreatmentLogController TreatmentLog(MockBehavior repositories = MockBehavior.Loose) =>
        new(
            new TreatmentRecordsReader(new ServiceCollection()
                .AddSingleton(new Mock<IBolusRepository>(repositories).Object)
                .AddSingleton(new Mock<ICarbIntakeRepository>(repositories).Object)
                .AddSingleton(new Mock<IBGCheckRepository>(repositories).Object)
                .AddSingleton(new Mock<INoteRepository>(repositories).Object)
                .AddSingleton(new Mock<IDeviceEventRepository>(repositories).Object)
                .AddSingleton(new Mock<IBasalInjectionRepository>(repositories).Object)
                .AddSingleton(StateSpans(repositories))
                .BuildServiceProvider()),
            new StatisticsService(TimeProvider.System),
            InsulinDeliveryReaders.Over(),
            new Mock<IDeletedTreatmentsReader>(repositories).Object,
            Mock.Of<ITenantAccessor>(), Mock.Of<ITenantMembershipRepository>(), Mock.Of<ISubjectRepository>());

    [Theory]
    [InlineData(TreatmentLogController.MinDayCount - 1)]
    [InlineData(TreatmentLogController.MaxDayCount + 1)]
    [InlineData(int.MaxValue)]
    public async Task TreatmentLogDayCount_OutOfRange_IsRefusedNamingTheParameter(int dayCount)
    {
        using var host = ControllerPipelineHost.For(TreatmentLog(MockBehavior.Strict));

        var response = await host.GetTestClient().GetAsync($"/api/v4/treatment-log/stats?{TreatmentLogRange}&dayCount={dayCount}");

        await ProblemBody.AssertRefusedAsync(response, "dayCount");
    }

    [Theory]
    [InlineData(TreatmentLogController.MinDayCount)]
    [InlineData(TreatmentLogController.MaxDayCount)]
    public async Task TreatmentLogDayCount_AtItsBound_IsAccepted(int dayCount)
    {
        using var host = ControllerPipelineHost.For(TreatmentLog());

        var response = await host.GetTestClient().GetAsync($"/api/v4/treatment-log/stats?{TreatmentLogRange}&dayCount={dayCount}");

        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
    }

    private static IobController Iob(Mock<IIobCobSeriesReader> series) =>
        new(Mock.Of<IIobCalculator>(), Mock.Of<IIobCobReader>(), series.Object, TimeProvider.System);

    [Theory]
    [InlineData("intervalMinutes", AnalyticsIntervalBounds.MinMinutes - 1)]
    [InlineData("intervalMinutes", AnalyticsIntervalBounds.MaxMinutes + 1)]
    [InlineData("intervalMinutes", int.MaxValue)]
    [InlineData("hours", IobController.MinHours - 1)]
    [InlineData("hours", IobController.MaxHours + 1)]
    [InlineData("hours", int.MaxValue)]
    public async Task HourlyIob_OutOfRange_IsRefusedNamingTheParameter(string parameter, int value)
    {
        var series = new Mock<IIobCobSeriesReader>(MockBehavior.Strict);
        using var host = ControllerPipelineHost.For(Iob(series));

        var response = await host.GetTestClient().GetAsync($"/api/v1/iob/hourly?{parameter}={value}");

        await ProblemBody.AssertRefusedAsync(response, parameter);
        series.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData("intervalMinutes", AnalyticsIntervalBounds.MinMinutes)]
    [InlineData("intervalMinutes", AnalyticsIntervalBounds.MaxMinutes)]
    [InlineData("hours", IobController.MinHours)]
    [InlineData("hours", IobController.MaxHours)]
    public async Task HourlyIob_AtItsBound_ReachesTheReader(string parameter, int value)
    {
        var series = new Mock<IIobCobSeriesReader>();
        series
            .Setup(s => s.ReadSeriesAsync(
                It.IsAny<IobCobSeriesWindow>(), It.IsAny<long>(), false, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new IobCobSeriesReading(
                [], [], [], [], PumpSuspensions.None, new TherapyTimeline([new TherapySegment(0, long.MaxValue, new TherapySnapshot(
                    null, 30.0, null, null, 0,
                    [new ScheduleEntry { TimeAsSeconds = 0, Value = 50 }],
                    [new ScheduleEntry { TimeAsSeconds = 0, Value = 10 }]))]),
                new ScheduledBasal([], [])));
        using var host = ControllerPipelineHost.For(Iob(series));

        var response = await host.GetTestClient().GetAsync($"/api/v1/iob/hourly?{parameter}={value}");

        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, body);
        JsonDocument.Parse(body).RootElement.GetProperty(parameter).GetInt32().Should().Be(value);
        series.Verify(s => s.ReadSeriesAsync(
            It.IsAny<IobCobSeriesWindow>(), It.IsAny<long>(), false, It.IsAny<CancellationToken>()), Times.Once);
    }
}
