using FluentAssertions;
using Xunit;

namespace Nocturne.Core.Models.Tests;

[Trait("Category", "Unit")]
public class TemporaryTargetStatesTests
{
    [Theory]
    [InlineData("Cancelled", true)]
    [InlineData("cancelled", true)]
    [InlineData("CANCELLED", true)]
    [InlineData("cAnCeLlEd", true)]
    [InlineData("Active", false)]
    [InlineData("active", false)]
    [InlineData("Canceled", false)]
    [InlineData("cancelled ", false)]
    [InlineData("1", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void IsCancelled_ReadsTheStateInAnyCase(string? state, bool cancelled)
    {
        TemporaryTargetStates.IsCancelled(state).Should().Be(cancelled);
    }

    [Theory]
    [InlineData("Active", TemporaryTargetState.Active)]
    [InlineData("active", TemporaryTargetState.Active)]
    [InlineData("CANCELLED", TemporaryTargetState.Cancelled)]
    [InlineData("0", null)]
    [InlineData("Active,Cancelled", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void Of_NamesTheMemberInAnyCase(string? state, TemporaryTargetState? expected)
    {
        TemporaryTargetStates.Of(state).Should().Be(expected);
    }

    /// <summary>A query reads the same states the in-memory rule does.</summary>
    [Fact]
    public void IsCancelledExpression_MatchesExactlyTheStatesIsCancelledDoes()
    {
        string?[] states =
        [
            .. Enum.GetNames<TemporaryTargetState>(), "cancelled", "CANCELLED", "cAnCeLlEd", "active", "Canceled", "cancelled ", "", null,
        ];
        var query = TemporaryTargetStates.IsCancelledExpression.Compile();

        states.Where(query).Should().Equal(states.Where(TemporaryTargetStates.IsCancelled));
        states.Where(query).Should().NotBeEmpty().And.OnlyContain(s => TemporaryTargetStates.Of(s) == TemporaryTargetState.Cancelled);
    }
}
