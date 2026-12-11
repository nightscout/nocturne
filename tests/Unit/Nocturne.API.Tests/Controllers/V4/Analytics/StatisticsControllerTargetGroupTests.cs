using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using Nocturne.API.Controllers.V4.Analytics;
using Nocturne.Core.Clinical.Statistics;
using Nocturne.Core.Models.V4;

namespace Nocturne.API.Tests.Controllers.V4.Analytics;

/// <summary>
/// The analytics POSTs judge by the person's target group and by nothing the body sends. Half the
/// readings sit at 120 mg/dL (inside 63-140) and half at 160 mg/dL (above 140, inside 70-180).
/// </summary>
public partial class StatisticsControllerTests
{
    private static readonly DateTime TargetGroupDay = new(2026, 3, 1, 0, 0, 0, DateTimeKind.Utc);

    private const string WideThresholdsConfig =
        "\"config\":{\"thresholds\":{\"low\":40,\"targetBottom\":40,\"targetTop\":400,\"high\":400}}";

    private static List<SensorGlucose> HalfAbovePregnancyRange() =>
        Enumerable.Range(0, 288)
            .Select(i => new SensorGlucose
            {
                Mgdl = i % 2 == 0 ? 120 : 160,
                Timestamp = TargetGroupDay.AddMinutes(i * 5),
            })
            .ToList();

    private static T Deserialise<T>(string json) =>
        JsonSerializer.Deserialize<T>(json, JsonSerializerOptions.Web)!;

    private StatisticsController ControllerForTargetGroup(DiabetesPopulation group)
    {
        _patientRecordsMock.Setup(r => r.GetTargetPopulationAsync(It.IsAny<CancellationToken>())).ReturnsAsync(group);
        return CreateController(statisticsService: new StatisticsService(TimeProvider.System));
    }

    [Fact]
    public async Task ExtendedAnalytics_IgnoresThresholdsInTheBodyAndJudgesByThePersonsTargetGroup()
    {
        var request = Deserialise<ExtendedGlucoseAnalyticsRequest>("{" + WideThresholdsConfig + "}");
        request.Entries = HalfAbovePregnancyRange();

        var result = await ControllerForTargetGroup(DiabetesPopulation.PregnancyType1).AnalyzeGlucoseDataExtended(request);

        var analytics = result.Result.Should().BeOfType<OkObjectResult>().Subject
            .Value.Should().BeOfType<ExtendedGlucoseAnalytics>().Subject;
        analytics.TimeInRange.Thresholds!.TargetTop.Should().Be(140);
        analytics.TimeInRange.Percentages.Target.Should().BeApproximately(50, 0.5);
    }

    [Fact]
    public async Task ComprehensiveAnalytics_IgnoresThresholdsInTheBodyAndJudgesByThePersonsTargetGroup()
    {
        var request = Deserialise<GlucoseAnalyticsRequest>("{" + WideThresholdsConfig + "}");
        request.Entries = HalfAbovePregnancyRange();

        var result = await ControllerForTargetGroup(DiabetesPopulation.PregnancyType1).AnalyzeGlucoseData(request);

        var analytics = result.Result.Should().BeOfType<OkObjectResult>().Subject
            .Value.Should().BeOfType<GlucoseAnalytics>().Subject;
        analytics.TimeInRange.Thresholds!.TargetTop.Should().Be(140);
        analytics.TimeInRange.Percentages.Target.Should().BeApproximately(50, 0.5);
    }

    [Fact]
    public async Task ComprehensiveAnalytics_ForAPersonOnTheDefaultGroup_JudgesBy70To180()
    {
        var result = await ControllerForTargetGroup(TargetGroups.Default)
            .AnalyzeGlucoseData(new GlucoseAnalyticsRequest { Entries = HalfAbovePregnancyRange() });

        var analytics = result.Result.Should().BeOfType<OkObjectResult>().Subject
            .Value.Should().BeOfType<GlucoseAnalytics>().Subject;
        analytics.TimeInRange.Percentages.Target.Should().BeApproximately(100, 0.5);
    }

    private async Task<GlucoseAnalytics> LastDayOfMultiPeriodFor(DiabetesPopulation group)
    {
        var now = DefaultNow.UtcDateTime;
        SetupGlucose(Enumerable.Range(1, 288)
            .Select(i => new SensorGlucose { Timestamp = now.AddMinutes(-5 * i), Mgdl = i % 2 == 0 ? 120 : 160 })
            .ToList());
        SetupEmptyTreatments();

        var result = await ControllerForTargetGroup(group).GetMultiPeriodStatistics();

        return result.Result.Should().BeOfType<OkObjectResult>().Subject
            .Value.Should().BeOfType<MultiPeriodStatistics>().Subject.LastDay!.Analytics!;
    }

    [Fact]
    public async Task MultiPeriod_ForAPersonOnAPregnancyGroup_JudgesTimeInRangeAgainstThatGroupsBand()
    {
        var analytics = await LastDayOfMultiPeriodFor(DiabetesPopulation.PregnancyType1);

        analytics.TimeInRange.Thresholds!.TargetTop.Should().Be(140);
        analytics.TimeInRange.Percentages.Target.Should().BeApproximately(50, 0.5);
    }

    [Fact]
    public async Task MultiPeriod_ForAPersonOnTheDefaultGroup_JudgesBy70To180()
    {
        var analytics = await LastDayOfMultiPeriodFor(TargetGroups.Default);

        analytics.TimeInRange.Thresholds!.TargetTop.Should().Be(180);
        analytics.TimeInRange.Percentages.Target.Should().BeApproximately(100, 0.5);
    }

    [Fact]
    public async Task TimeInRange_JudgesByThePersonsTargetGroup()
    {
        var request = new TimeInRangeRequest { Entries = HalfAbovePregnancyRange() };

        var result = await ControllerForTargetGroup(DiabetesPopulation.PregnancyType1).CalculateTimeInRange(request);

        var metrics = result.Result.Should().BeOfType<OkObjectResult>().Subject
            .Value.Should().BeOfType<TimeInRangeMetrics>().Subject;
        metrics.Thresholds!.TargetTop.Should().Be(140);
        metrics.Percentages.Target.Should().BeApproximately(50, 0.5);
    }

    [Fact]
    public async Task TimeInRange_JudgesTheDefaultGroupByTheStandardRange()
    {
        var request = new TimeInRangeRequest { Entries = HalfAbovePregnancyRange() };

        var result = await ControllerForTargetGroup(TargetGroups.Default).CalculateTimeInRange(request);

        var metrics = result.Result.Should().BeOfType<OkObjectResult>().Subject
            .Value.Should().BeOfType<TimeInRangeMetrics>().Subject;
        metrics.Thresholds!.TargetTop.Should().Be(180);
        metrics.Percentages.Target.Should().BeApproximately(100, 0.5);
    }

    [Fact]
    public async Task TimeInRange_IgnoresThresholdsInTheBody()
    {
        var request = Deserialise<TimeInRangeRequest>(
            "{\"thresholds\":{\"low\":40,\"targetBottom\":40,\"targetTop\":400,\"high\":400}}");
        request.Entries = HalfAbovePregnancyRange();

        var result = await ControllerForTargetGroup(DiabetesPopulation.PregnancyType1).CalculateTimeInRange(request);

        var metrics = result.Result.Should().BeOfType<OkObjectResult>().Subject
            .Value.Should().BeOfType<TimeInRangeMetrics>().Subject;
        metrics.Thresholds!.TargetTop.Should().Be(140);
        metrics.Percentages.Target.Should().BeApproximately(50, 0.5);
    }

    [Theory]
    [InlineData(DiabetesPopulation.PregnancyType1)]
    [InlineData(DiabetesPopulation.Elderly)]
    public async Task ClinicalAssessment_JudgesByThePersonsTargetGroup(DiabetesPopulation group)
    {
        _patientRecordsMock.Setup(r => r.GetTargetPopulationAsync(It.IsAny<CancellationToken>())).ReturnsAsync(group);
        _statsServiceMock
            .Setup(s => s.AssessAgainstTargets(It.IsAny<GlucoseAnalytics>(), It.IsAny<DiabetesPopulation>()))
            .Returns(new ClinicalTargetAssessment());

        await CreateController().AssessAgainstTargets(new ClinicalAssessmentRequest());

        _statsServiceMock.Verify(s => s.AssessAgainstTargets(It.IsAny<GlucoseAnalytics>(), group), Times.Once);
    }

    [Fact]
    public async Task ClinicalAssessment_IgnoresAPopulationInTheBody()
    {
        var request = Deserialise<ClinicalAssessmentRequest>("{\"population\":\"Elderly\"}");
        _patientRecordsMock.Setup(r => r.GetTargetPopulationAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(DiabetesPopulation.PregnancyType1);
        _statsServiceMock
            .Setup(s => s.AssessAgainstTargets(It.IsAny<GlucoseAnalytics>(), It.IsAny<DiabetesPopulation>()))
            .Returns(new ClinicalTargetAssessment());

        await CreateController().AssessAgainstTargets(request);

        _statsServiceMock.Verify(
            s => s.AssessAgainstTargets(It.IsAny<GlucoseAnalytics>(), DiabetesPopulation.PregnancyType1), Times.Once);
        _statsServiceMock.Verify(
            s => s.AssessAgainstTargets(It.IsAny<GlucoseAnalytics>(), DiabetesPopulation.Elderly), Times.Never);
    }
}
