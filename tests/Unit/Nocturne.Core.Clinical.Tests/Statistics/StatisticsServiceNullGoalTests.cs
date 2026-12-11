using Nocturne.Core.Clinical.Statistics;

namespace Nocturne.Core.Clinical.Tests.Statistics;

/// <summary>
/// A goal the consensus does not set for a population is no goal: not assessed, not counted, never a zero a measurement meets or misses.
/// </summary>
public class StatisticsServiceNullGoalTests
{
    private readonly StatisticsService _service = new(TimeProvider.System);

    private static GlucoseAnalytics Readings(double target, double veryLow, double veryHigh, double cv) => new()
    {
        BasicStats = new BasicGlucoseStats { Count = 100 },
        TimeInRange = new TimeInRangeMetrics
        {
            Percentages = new TimeInRangePercentages { Target = target, VeryLow = veryLow, VeryHigh = veryHigh },
        },
        GlycemicVariability = new GlycemicVariability { CoefficientOfVariation = cv },
    };

    [Fact]
    public void ForOlderPeople_TheVeryLowAndAboveRangeGoalsAreNotAssessedAndNotCounted()
    {
        var result = _service.AssessAgainstTargets(Readings(target: 60, veryLow: 3, veryHigh: 2, cv: 30), DiabetesPopulation.Elderly);

        new[] { result.VeryLowAssessment, result.TARAssessment }
            .Should().OnlyContain(a => a.Status == TargetStatus.NotAssessed && a.TargetValue == null);
        result.TotalTargets.Should().Be(4);
        result.TargetsAssessed.Should().Be(4);
        result.PriorityAreas.Should().NotContain(a => a.Key == InsightKey.ReduceSevereHypoglycemia);
    }

    [Fact]
    public void AnOlderPersonsInsightsStateTheGoalsOfTheirGroup()
    {
        var missed = _service.AssessAgainstTargets(Readings(target: 30, veryLow: 3, veryHigh: 20, cv: 50), DiabetesPopulation.Elderly);
        var met = _service.AssessAgainstTargets(Readings(target: 60, veryLow: 0, veryHigh: 0, cv: 30), DiabetesPopulation.Elderly);

        missed.ActionableInsights.Select(i => (i.Key, i.Context["target"])).Should().Equal(
            (InsightKey.TimeBelowRange, 1d),
            (InsightKey.TimeInRange, 50d),
            (InsightKey.TimeVeryHigh, 10d),
            (InsightKey.Variability, 36d));
        missed.PriorityAreas.Select(i => i.Key).Should().Equal(
            InsightKey.ReduceHypoglycemia, InsightKey.IncreaseTIR, InsightKey.ReduceSevereHyperglycemia, InsightKey.ReduceVariability);
        met.Strengths.Should().ContainSingle(i => i.Key == InsightKey.TimeInRangeExcellent)
            .Which.Context["target"].Should().Be(50);
    }

    [Fact]
    public void ForPregnancyWithType2OrGestational_OnlyTheVariabilityGoalIsJudged_AndNoGradeIsGiven()
    {
        var result = _service.AssessAgainstTargets(Readings(target: 10, veryLow: 20, veryHigh: 30, cv: 30), DiabetesPopulation.Pregnancy);

        new[] { result.TIRAssessment, result.TBRAssessment, result.VeryLowAssessment, result.TARAssessment, result.VeryHighAssessment }
            .Should().OnlyContain(a => a.Status == TargetStatus.NotAssessed && a.TargetValue == null);
        result.CVAssessment.Status.Should().Be(TargetStatus.Met);
        result.TotalTargets.Should().Be(1);
        result.TargetsMet.Should().Be(1);
        result.TotalTargets.Should().BeLessThan(StatisticsService.MinimumGradedGoals);
        result.OverallAssessment.Should().Be(ClinicalAssessmentLevel.InsufficientData);
        result.ActionableInsights.Should().NotContain(i => i.Key == InsightKey.AllTargetsAchieved);
        result.PriorityAreas.Should().BeEmpty();
    }

    [Fact]
    public void ForType1Pregnancy_TheVeryHighGoalIsNotAssessed()
    {
        var result = _service.AssessAgainstTargets(Readings(target: 80, veryLow: 0, veryHigh: 40, cv: 30), DiabetesPopulation.PregnancyType1);

        result.VeryHighAssessment.Status.Should().Be(TargetStatus.NotAssessed);
        result.TotalTargets.Should().Be(5);
        result.PriorityAreas.Should().NotContain(a => a.Key == InsightKey.ReduceSevereHyperglycemia);
    }

    [Theory]
    [InlineData(80, 0, 3, 30, 6, ClinicalAssessmentLevel.Excellent)]
    [InlineData(80, 0, 3, 50, 5, ClinicalAssessmentLevel.Good)]
    [InlineData(80, 0, 10, 50, 4, ClinicalAssessmentLevel.Good)]
    [InlineData(40, 0, 10, 50, 3, ClinicalAssessmentLevel.NeedsAttention)]
    [InlineData(40, 5, 10, 50, 1, ClinicalAssessmentLevel.NeedsSignificantImprovement)]
    public void TheOverallGradeIsTheShareOfCountedGoalsMet(
        double target, double veryLow, double veryHigh, double cv, int met, ClinicalAssessmentLevel level)
    {
        var result = _service.AssessAgainstTargets(Readings(target, veryLow, veryHigh, cv), DiabetesPopulation.Type1Adult);

        result.TotalTargets.Should().Be(6);
        result.TargetsMet.Should().Be(met);
        result.OverallAssessment.Should().Be(level);
    }

    [Theory]
    [InlineData(80, 0, 2, 30, 4, ClinicalAssessmentLevel.Excellent)]
    [InlineData(80, 3, 2, 30, 3, ClinicalAssessmentLevel.Good)]
    [InlineData(80, 3, 2, 50, 2, ClinicalAssessmentLevel.NeedsAttention)]
    [InlineData(30, 3, 2, 50, 1, ClinicalAssessmentLevel.NeedsSignificantImprovement)]
    public void AGradeOnFewerGoalsStillUsesTheShareMet(
        double target, double veryLow, double veryHigh, double cv, int met, ClinicalAssessmentLevel level)
    {
        var result = _service.AssessAgainstTargets(Readings(target, veryLow, veryHigh, cv), DiabetesPopulation.Elderly);

        result.TotalTargets.Should().Be(4);
        result.TargetsMet.Should().Be(met);
        result.OverallAssessment.Should().Be(level);
    }

    [Theory]
    [InlineData(2, 2, 2, ClinicalAssessmentLevel.InsufficientData)]
    [InlineData(3, 3, 3, ClinicalAssessmentLevel.Excellent)]
    [InlineData(2, 3, 3, ClinicalAssessmentLevel.Good)]
    [InlineData(1, 3, 3, ClinicalAssessmentLevel.NeedsAttention)]
    [InlineData(0, 3, 3, ClinicalAssessmentLevel.NeedsSignificantImprovement)]
    [InlineData(3, 4, 4, ClinicalAssessmentLevel.Good)]
    [InlineData(2, 4, 4, ClinicalAssessmentLevel.NeedsAttention)]
    [InlineData(1, 4, 4, ClinicalAssessmentLevel.NeedsSignificantImprovement)]
    [InlineData(3, 3, 2, ClinicalAssessmentLevel.InsufficientData)]
    public void TheOverallGradeNeedsThreeGoalsAndAssessmentOfAll(int met, int total, int assessed, ClinicalAssessmentLevel level)
    {
        StatisticsService.GradeOf(met, total, assessed).Should().Be(level);
    }
}
