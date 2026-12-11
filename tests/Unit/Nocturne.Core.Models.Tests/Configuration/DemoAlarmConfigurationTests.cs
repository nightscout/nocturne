using FluentAssertions;
using Nocturne.Core.Constants;
using Nocturne.Core.Models.Configuration;
using Xunit;

namespace Nocturne.Core.Models.Tests.Configuration;

[Trait("Category", "Unit")]
public class DemoAlarmConfigurationTests
{
    [Fact]
    public void TheFourSampleProfilesComeInOrder()
    {
        var config = DemoAlarmConfiguration.Create();

        config.Profiles.Select(p => (p.Id, p.Description, p.DisplayOrder, p.PersistenceMinutes, p.Priority, p.Audio.AscendingVolume, p.Audio.StartVolume, p.Audio.MaxVolume, p.Audio.AscendDurationSeconds))
            .Should().Equal(
                ("demo-urgent-low", "Critical low glucose alarm", 0, 0, AlarmPriority.Critical, true, 50, 100, 30),
                ("demo-low", "Low glucose warning", 1, 5, AlarmPriority.High, false, 20, 80, 30),
                ("demo-high", "High glucose warning", 2, 15, AlarmPriority.Normal, false, 20, 70, 30),
                ("demo-urgent-high", "Critical high glucose alarm", 3, 10, AlarmPriority.High, true, 40, 100, 45));

        config.Profiles.Select(p => (p.Id, p.OverrideQuietHours, p.Visual.ScreenFlash, p.Visual.ShowEmergencyContacts, p.Visual.FlashColor, p.Snooze.DefaultMinutes))
            .Should().Equal(
                ("demo-urgent-low", true, true, true, "var(--glucose-very-high)", 5),
                ("demo-low", false, false, false, "var(--glucose-low)", 15),
                ("demo-high", false, false, false, "var(--glucose-high)", 30),
                ("demo-urgent-high", true, true, true, "var(--glucose-very-high)", 15));
    }

    [Fact]
    public void AlarmsAndSoundAreOnAndOneContactIsOffered()
    {
        var config = DemoAlarmConfiguration.Create();

        config.Enabled.Should().BeTrue();
        config.SoundEnabled.Should().BeTrue();
        config.GlobalVolume.Should().Be(70);
        config.EmergencyContacts.Select(c => (c.Id, c.Name, c.Phone, c.Enabled))
            .Should().Equal(("demo-contact-1", "Jane Doe", "+1 555-0123", true));
    }

    [Fact]
    public void TheGlucoseThresholdsAreTheConsensusOnesOfTheDefaultTargetGroup()
    {
        var consensus = ClinicalTargets.ForPopulation(TargetGroups.Default);
        var profiles = DemoAlarmConfiguration.Create().Profiles.ToDictionary(p => p.AlarmType);

        profiles[AlarmTriggerType.UrgentLow].Threshold.Should().Be((int)GlucoseConstants.VeryLowMgdl);
        profiles[AlarmTriggerType.Low].Threshold.Should().Be((int)consensus.TargetLow);
        profiles[AlarmTriggerType.High].Threshold.Should().Be((int)consensus.TargetHigh);
        profiles[AlarmTriggerType.UrgentHigh].Threshold.Should().Be((int)GlucoseConstants.VeryHighMgdl);
    }
}
