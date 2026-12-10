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
    public void TheConsensusEdgesAreWholeNumbersOfMilligramsPerDecilitre()
    {
        var consensus = ClinicalTargets.ForPopulation(TargetGroups.Default);

        (consensus.TargetLow % 1).Should().Be(0);
        (consensus.TargetHigh % 1).Should().Be(0);
    }
}
