using Nocturne.Core.Clinical.Statistics;
using Nocturne.Core.Models.V4;

namespace Nocturne.Core.Clinical.Tests.Statistics;

/// <summary>
/// <see cref="StatisticsService.AnalyzeGlucoseFigures"/> leaves out the metrics a review does not state and changes
/// none of those it does.
/// </summary>
public class GlucoseFiguresOnlyTests
{
    private static readonly DateTime Start = new(2026, 3, 1, 0, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime End = Start.AddDays(14);

    private readonly StatisticsService _sut = new(TimeProvider.System);

    private static List<SensorGlucose> Readings(int days, int gapEvery = 0) =>
        Enumerable.Range(0, days * 288)
            .Where(i => gapEvery == 0 || i % gapEvery != 0)
            .Select(i => new SensorGlucose
            {
                Mgdl = 60 + i * 37 % 260,
                Timestamp = Start.AddMinutes(i * 5),
            })
            .ToList();

    private ExtendedGlucoseAnalytics Full(List<SensorGlucose> readings, DiabetesPopulation population) =>
        _sut.AnalyzeGlucoseDataExtended(readings, [], [], 14, Start, End, population, TimeZoneInfo.Utc);

    private ExtendedGlucoseAnalytics Figures(List<SensorGlucose> readings, DiabetesPopulation population) =>
        _sut.AnalyzeGlucoseFigures(readings, 14, Start, End, population, TimeZoneInfo.Utc);

    [Theory]
    [InlineData(14, 0, DiabetesPopulation.Type1Adult)]
    [InlineData(14, 7, DiabetesPopulation.Type1Adult)]
    [InlineData(3, 0, DiabetesPopulation.Type1Adult)]
    [InlineData(0, 0, DiabetesPopulation.Type1Adult)]
    [InlineData(14, 0, DiabetesPopulation.PregnancyType1)]
    public void The_figures_a_review_states_are_the_ones_the_full_analysis_gives(
        int days, int gapEvery, DiabetesPopulation population)
    {
        var readings = Readings(days, gapEvery);

        var full = Full(readings, population);
        var lean = Figures(readings, population);

        lean.TimeInRange.Should().BeEquivalentTo(full.TimeInRange);
        lean.BasicStats.Should().BeEquivalentTo(full.BasicStats);
        lean.GMI.Should().BeEquivalentTo(full.GMI);
        lean.GRI.Should().BeEquivalentTo(full.GRI);
        lean.DataQuality.Should().BeEquivalentTo(full.DataQuality);
        lean.Reliability.Should().BeEquivalentTo(full.Reliability);
        (lean.GlycemicVariability is null).Should().Be(full.GlycemicVariability is null);
        if (full.GlycemicVariability is { } variability)
        {
            lean.GlycemicVariability!.CoefficientOfVariation.Should().Be(variability.CoefficientOfVariation);
            lean.GlycemicVariability.StandardDeviation.Should().Be(variability.StandardDeviation);
        }
    }

    [Fact]
    public void The_full_analysis_computes_every_variability_metric_and_assessment()
    {
        var full = Full(Readings(14), TargetGroups.Default);

        full.GlycemicVariability!.MeanAmplitudeGlycemicExcursions.Should().BeGreaterThan(0);
        full.DataSufficiency.DaysWithData.Should().BeGreaterThan(0);
        full.ClinicalAssessment.Should().NotBeEquivalentTo(new ClinicalTargetAssessment());
    }

    [Fact]
    public void The_full_analysis_summarises_treatments_and_the_figures_never_do()
    {
        var bolus = new Bolus { Timestamp = Start, Insulin = 2 };

        _sut.AnalyzeGlucoseDataExtended(
            Readings(14), [bolus], [], 14, Start, End, TargetGroups.Default, TimeZoneInfo.Utc)
            .TreatmentSummary.Should().NotBeNull();
        Figures(Readings(14), TargetGroups.Default).TreatmentSummary.Should().BeNull();
    }

    [Fact]
    public void The_base_analysis_computes_every_variability_metric()
    {
        var analytics = _sut.AnalyzeGlucoseData(Readings(14), [], [], 14, TargetGroups.Default, Start, End, null, TimeZoneInfo.Utc);

        analytics.GlycemicVariability!.MeanAmplitudeGlycemicExcursions.Should().BeGreaterThan(0);
    }

    [Fact]
    public void The_other_variability_metrics_and_assessments_are_not_computed()
    {
        var lean = Figures(Readings(14), TargetGroups.Default);

        lean.GlycemicVariability.Should().NotBeNull();
        lean.GlycemicVariability!.MeanAmplitudeGlycemicExcursions.Should().BeNull();
        lean.GlycemicVariability.JIndex.Should().Be(0);
        lean.DataSufficiency.DaysWithData.Should().Be(0);
        lean.ClinicalAssessment.Should().BeEquivalentTo(new ClinicalTargetAssessment());
    }

    [Fact]
    public void Two_readings_are_enough_for_the_coefficient_of_variation_and_one_is_not()
    {
        ExtendedGlucoseAnalytics Of(int count) => _sut.AnalyzeGlucoseFigures(
            Readings(1).Take(count).ToList(), 1, Start, Start.AddDays(1), TargetGroups.Default, TimeZoneInfo.Utc);

        Of(2).GlycemicVariability.Should().NotBeNull();
        Of(1).GlycemicVariability.Should().BeNull();
    }
}
