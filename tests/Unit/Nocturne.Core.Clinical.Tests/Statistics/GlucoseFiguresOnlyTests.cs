using Nocturne.Core.Clinical.Statistics;
using Nocturne.Core.Models.V4;

namespace Nocturne.Core.Clinical.Tests.Statistics;

/// <summary>
/// <see cref="ExtendedAnalysisConfig.GlucoseFiguresOnly"/> leaves out the metrics a review does not state and changes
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

    private ExtendedGlucoseAnalytics Analyse(List<SensorGlucose> readings, bool figuresOnly, DiabetesPopulation population)
    {
        var config = figuresOnly
            ? new ExtendedAnalysisConfig { Thresholds = _sut.HourlyBandThresholds(population), GlucoseFiguresOnly = true }
            : null;
        return _sut.AnalyzeGlucoseDataExtended(readings, [], [], 14, Start, End, population, config, TimeZoneInfo.Utc);
    }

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

        var full = Analyse(readings, figuresOnly: false, population);
        var lean = Analyse(readings, figuresOnly: true, population);

        lean.TimeInRange.Should().BeEquivalentTo(full.TimeInRange);
        lean.BasicStats.Should().BeEquivalentTo(full.BasicStats);
        lean.GMI.Should().BeEquivalentTo(full.GMI);
        lean.GRI.Should().BeEquivalentTo(full.GRI);
        lean.DataQuality.Should().BeEquivalentTo(full.DataQuality);
        lean.Reliability.Should().BeEquivalentTo(full.Reliability);
        lean.GlycemicVariability?.CoefficientOfVariation.Should().Be(full.GlycemicVariability?.CoefficientOfVariation);
        lean.GlycemicVariability?.StandardDeviation.Should().Be(full.GlycemicVariability?.StandardDeviation);
    }

    [Fact]
    public void The_other_variability_metrics_and_assessments_are_not_computed()
    {
        var lean = Analyse(Readings(14), figuresOnly: true, TargetGroups.Default);

        lean.GlycemicVariability.Should().NotBeNull();
        lean.GlycemicVariability!.MeanAmplitudeGlycemicExcursions.Should().Be(0);
        lean.GlycemicVariability.JIndex.Should().Be(0);
        lean.DataSufficiency.DaysWithData.Should().Be(0);
    }

    [Fact]
    public void Without_the_flag_every_assessment_and_variability_metric_is_computed()
    {
        var readings = Readings(14);
        var bolus = new Bolus { Timestamp = Start, Insulin = 2 };

        var full = _sut.AnalyzeGlucoseDataExtended(
            readings, [bolus], [], 14, Start, End, TargetGroups.Default, null, TimeZoneInfo.Utc);

        full.GlycemicVariability!.MeanAmplitudeGlycemicExcursions.Should().BeGreaterThan(0);
        full.DataSufficiency.DaysWithData.Should().BeGreaterThan(0);
        full.ClinicalAssessment.Should().NotBeEquivalentTo(new ClinicalTargetAssessment());
        full.TreatmentSummary.Should().NotBeNull();
    }

    [Fact]
    public void The_flag_leaves_out_the_clinical_assessment_and_the_treatment_summary_whatever_is_given()
    {
        var config = new ExtendedAnalysisConfig { GlucoseFiguresOnly = true };

        var lean = _sut.AnalyzeGlucoseDataExtended(
            Readings(14), [new Bolus { Timestamp = Start, Insulin = 2 }], [new CarbIntake { Timestamp = Start, Carbs = 20 }],
            14, Start, End, TargetGroups.Default, config, TimeZoneInfo.Utc);

        lean.ClinicalAssessment.Should().BeEquivalentTo(new ClinicalTargetAssessment());
        lean.TreatmentSummary.Should().BeNull();
    }

    [Fact]
    public void Two_readings_are_enough_for_the_coefficient_of_variation_and_one_is_not()
    {
        var config = new ExtendedAnalysisConfig { GlucoseFiguresOnly = true };

        ExtendedGlucoseAnalytics Of(int count) => _sut.AnalyzeGlucoseDataExtended(
            Readings(1).Take(count).ToList(), [], [], 1, Start, Start.AddDays(1), TargetGroups.Default, config, TimeZoneInfo.Utc);

        Of(2).GlycemicVariability.Should().NotBeNull();
        Of(1).GlycemicVariability.Should().BeNull();
    }
}
