using FluentAssertions;
using Xunit;

namespace Nocturne.Core.Models.Tests;

public class ClinicalTargetsTests
{
    [Theory]
    [InlineData(DiabetesPopulation.Type1Adult, 154d, 8.6d, 7d)]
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

    [Theory]
    [InlineData(DiabetesPopulation.Type1Adult, 70d, 180d, 70d, 4d, 1d, 25d, 5d)]
    [InlineData(DiabetesPopulation.Elderly, 70d, 180d, 50d, 1d, null, null, 10d)]
    [InlineData(DiabetesPopulation.PregnancyType1, 63d, 140d, 70d, 4d, 1d, 25d, null)]
    [InlineData(DiabetesPopulation.Pregnancy, 63d, 140d, null, null, null, null, null)]
    public void EachTargetGroupMapsToItsConsensusRangeAndGoals_AndNullWhereTheConsensusSetsNone(
        DiabetesPopulation group,
        double low,
        double high,
        double? timeInRange,
        double? timeBelow,
        double? timeVeryLow,
        double? timeAbove,
        double? timeVeryHigh)
    {
        var targets = ClinicalTargets.ForPopulation(group);

        targets.TargetLow.Should().Be(low);
        targets.TargetHigh.Should().Be(high);
        targets.TargetTIR.Should().Be(timeInRange);
        targets.MaxTBR.Should().Be(timeBelow);
        targets.MaxTBRVeryLow.Should().Be(timeVeryLow);
        targets.MaxTAR.Should().Be(timeAbove);
        targets.MaxTARVeryHigh.Should().Be(timeVeryHigh);
    }

    [Fact]
    public void ThePopulationsAPersonCanChooseAreTheFourConsensusGroups_AndTheDefaultIsOneOfThem()
    {
        TargetGroups.Choices.Should().Equal(
            DiabetesPopulation.Type1Adult, DiabetesPopulation.Elderly, DiabetesPopulation.PregnancyType1, DiabetesPopulation.Pregnancy);
        TargetGroups.Choices.Should().Contain(TargetGroups.Default);
    }

    [Fact]
    public void ChoicesHoldEveryDefinedPopulationExactlyOnce()
    {
        TargetGroups.Choices.Should().BeEquivalentTo(Enum.GetValues<DiabetesPopulation>());
    }

    [Theory]
    [InlineData(DiabetesPopulation.Type1Adult, 0)]
    [InlineData(DiabetesPopulation.Elderly, 3)]
    [InlineData(DiabetesPopulation.Pregnancy, 4)]
    [InlineData(DiabetesPopulation.PregnancyType1, 5)]
    public void EachPopulationKeepsTheNumberStoredAndSentOnTheWire(DiabetesPopulation population, int number)
    {
        ((int)population).Should().Be(number);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(99)]
    [InlineData(-1)]
    public void APopulationThatIsNotDefinedIsRefusedAndNotJudgedAsTheDefaultGroup(int population)
    {
        var act = () => ClinicalTargets.ForPopulation((DiabetesPopulation)population);

        act.Should().Throw<ArgumentOutOfRangeException>();
    }
}
