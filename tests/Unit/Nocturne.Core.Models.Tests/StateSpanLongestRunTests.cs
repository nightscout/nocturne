using FluentAssertions;
using Nocturne.Core.Models;
using Xunit;

namespace Nocturne.Core.Models.Tests;

[Trait("Category", "Unit")]
public class StateSpanLongestRunTests
{
    [Fact]
    public void OnlyAnExerciseAndAPumpConnectionProblemHaveALongestRun()
    {
        Enum.GetValues<StateSpanCategory>()
            .Where(category => StateSpanLongestRun.Of(category) is not null)
            .Should().BeEquivalentTo([StateSpanCategory.Exercise, StateSpanCategory.PumpConnectivity]);
    }

    [Theory]
    [InlineData(StateSpanCategory.Exercise)]
    [InlineData(StateSpanCategory.PumpConnectivity)]
    public void TheLongestRunIsADay(StateSpanCategory category) =>
        StateSpanLongestRun.Of(category).Should().Be(TimeSpan.FromHours(24));
}
