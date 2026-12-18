using FluentAssertions;
using Nocturne.Core.Constants;
using Nocturne.Core.Models.Configuration;
using Xunit;

namespace Nocturne.Core.Models.Tests.Configuration;

[Trait("Category", "Unit")]
public class AlarmProfileConfigurationTests
{
    [Fact]
    public void TheGenericGlucoseThresholdsAreTheConsensusOnesOfTheDefaultTargetGroup()
    {
        var consensus = ClinicalTargets.ForPopulation(TargetGroups.Default);

        AlarmProfileConfiguration.DefaultFor(AlarmTriggerType.UrgentLow).Threshold.Should().Be((int)GlucoseConstants.VeryLowMgdl);
        AlarmProfileConfiguration.DefaultFor(AlarmTriggerType.Low).Threshold.Should().Be((int)consensus.TargetLow);
        AlarmProfileConfiguration.DefaultFor(AlarmTriggerType.High).Threshold.Should().Be((int)consensus.TargetHigh);
        AlarmProfileConfiguration.DefaultFor(AlarmTriggerType.UrgentHigh).Threshold.Should().Be((int)GlucoseConstants.VeryHighMgdl);
    }

    [Fact]
    public void TheDefaultThresholdsAreTheConsensusEdgesOfTheDefaultTargetGroupAndTheLevelTwoLimits()
    {
        var consensus = ClinicalTargets.ForPopulation(TargetGroups.Default);

        DefaultGlucoseThresholds.Low.Should().Be((int)consensus.TargetLow).And.Be(70);
        DefaultGlucoseThresholds.High.Should().Be((int)consensus.TargetHigh).And.Be(180);
        DefaultGlucoseThresholds.UrgentLow.Should().Be((int)GlucoseConstants.VeryLowMgdl).And.Be(54);
        DefaultGlucoseThresholds.UrgentHigh.Should().Be((int)GlucoseConstants.VeryHighMgdl).And.Be(250);
    }

    [Theory]
    [InlineData(AlarmTriggerType.Low, 70)]
    [InlineData(AlarmTriggerType.High, 180)]
    [InlineData(AlarmTriggerType.UrgentLow, 54)]
    [InlineData(AlarmTriggerType.UrgentHigh, 250)]
    public void EachGenericAlarmStartsFromTheDefaultThreshold(AlarmTriggerType type, int expected)
    {
        AlarmProfileConfiguration.DefaultFor(type).Threshold.Should().Be(expected);
    }

    [Theory]
    [InlineData(AlarmTriggerType.RisingFast)]
    [InlineData(AlarmTriggerType.FallingFast)]
    public void EachFastTrendAlarmStartsFromTheDoubleArrowRate(AlarmTriggerType type)
    {
        AlarmProfileConfiguration.DefaultFor(type).Threshold.Should().Be((int)GlucoseConstants.DoubleArrowMgdlPerMinute);
    }

    [Fact]
    public void TheConsensusEdgesAreWholeNumbersOfMilligramsPerDecilitre()
    {
        var consensus = ClinicalTargets.ForPopulation(TargetGroups.Default);

        (consensus.TargetLow % 1).Should().Be(0);
        (consensus.TargetHigh % 1).Should().Be(0);
    }
}
