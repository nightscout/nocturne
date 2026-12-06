using FluentAssertions;
using Xunit;

namespace Nocturne.Core.Models.Tests;

public class ClinicalTargetsTests
{
    [Theory]
    [InlineData(DiabetesPopulation.Type1Adult, 154d, 8.6d, 7d)]
    [InlineData(DiabetesPopulation.Type2Adult, 154d, 8.6d, 7d)]
    [InlineData(DiabetesPopulation.Type1Pediatric, 154d, 8.6d, 7d)]
    [InlineData(DiabetesPopulation.Elderly, null, null, null)]
    [InlineData(DiabetesPopulation.Pregnancy, null, null, null)]
    [InlineData(DiabetesPopulation.PregnancyType1, null, null, null)]
    public void MeanGlucoseAndGmiGoals_AreTheAgpGoalsWhereTheConsensusSetsThem(
        DiabetesPopulation population,
        double? meanGlucoseMgdl,
        double? meanGlucoseMmol,
        double? gmiPercent)
    {
        var targets = ClinicalTargets.ForPopulation(population);

        targets.TargetMeanGlucose.Should().Be(meanGlucoseMgdl);
        targets.TargetMeanGlucoseMmol.Should().Be(meanGlucoseMmol);
        targets.TargetGmi.Should().Be(gmiPercent);
    }
}
