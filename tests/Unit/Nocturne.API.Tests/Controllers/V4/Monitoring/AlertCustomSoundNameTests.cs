using Nocturne.API.Controllers.V4.Monitoring;
using Nocturne.Infrastructure.Data.Entities;

namespace Nocturne.API.Tests.Controllers.V4.Monitoring;

public class AlertCustomSoundNameTests
{
    [Fact]
    public void A_name_the_column_can_hold_is_kept()
    {
        var name = new string('a', AlertCustomSoundEntity.MaxNameLength - 4) + ".mp3";

        AlertCustomSoundsController.SoundName(name).Should().Be(name);
    }

    [Fact]
    public void A_longer_name_is_cut_before_its_extension()
    {
        var name = AlertCustomSoundsController.SoundName(new string('a', 300) + ".mp3");

        name.Should().HaveLength(AlertCustomSoundEntity.MaxNameLength).And.EndWith("a.mp3");
    }

    [Fact]
    public void A_cut_does_not_split_a_character()
    {
        var name = AlertCustomSoundsController.SoundName("a" + string.Concat(Enumerable.Repeat("\U0001F514", 100)));

        name.Length.Should().BeLessThanOrEqualTo(AlertCustomSoundEntity.MaxNameLength);
        char.IsLowSurrogate(name[^1]).Should().BeTrue();
    }
}
