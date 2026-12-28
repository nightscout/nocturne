using FluentAssertions;
using Nocturne.Core.Models.V4;
using Xunit;

namespace Nocturne.Core.Models.Tests;

public class ProfileDisplayNameTests
{
    [Theory]
    [InlineData("Weekday", "Weekday")]
    [InlineData("Base (90%)@@@@@1700000000000", "Base (90%)")]
    [InlineData("Base (90%)@@@@@1700000000000@@@@@1700000900000 (90%)@@@@@1700001800000", "Base (90%)")]
    [InlineData("Base@@@@@1700000000000 (90%)", "Base")]
    [InlineData("a@@@@b", "a@@@@b")]
    [InlineData("@@@@@1700000000000", "@@@@@1700000000000")]
    [InlineData("", "")]
    public void Of_IsTheTextBeforeTheFirstMarker(string name, string shown) =>
        ProfileDisplayName.Of(name).Should().Be(shown);

    [Fact]
    public void AnActivation_KeepsItsFullNameBesideTheOneToShow()
    {
        const string name = "Base (90%)@@@@@1700000000000 (90%)@@@@@1700000900000";

        var served = ProfileActivationDto.From(new ProfileActivation { BaseProfileName = name, Percentage = 80 });

        served.BaseProfileName.Should().Be(name);
        served.DisplayName.Should().Be("Base (90%)");
        served.Percentage.Should().Be(80);
    }
}
