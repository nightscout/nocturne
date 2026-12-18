using FluentAssertions;
using Nocturne.Connectors.Core.Models;
using Xunit;

namespace Nocturne.Connectors.Core.Tests.Models;

public class SourceReadRangeTests
{
    /// <summary>Reads <c>sequence:position</c>, and nothing from any other id.</summary>
    private static SourcePosition? PositionOf(string legacyId) =>
        legacyId.Split(':') is [var sequence, var at] ? new SourcePosition(sequence, long.Parse(at)) : null;

    private static SourceReadRange Read(params string[] legacyIds) => new(legacyIds, PositionOf);

    [Theory]
    [InlineData("a:9", true)]
    [InlineData("a:10", false)]
    [InlineData("a:15", false)]
    [InlineData("a:20", false)]
    [InlineData("a:21", true)]
    public void The_range_runs_from_the_first_position_to_the_last_and_holds_both(string absent, bool leftOut) =>
        Read("a:20", "a:10", "a:12").LeftOut(absent).Should().Be(leftOut);

    [Theory]
    [InlineData("a:9", true)]
    [InlineData("a:10", false)]
    [InlineData("a:11", true)]
    public void A_batch_of_one_read_one_position(string absent, bool leftOut) =>
        Read("a:10").LeftOut(absent).Should().Be(leftOut);

    [Theory]
    [InlineData("a:15", false)]
    [InlineData("b:15", true)]
    [InlineData("b:150", false)]
    [InlineData("a:150", true)]
    [InlineData("c:15", true)]
    public void Each_sequence_has_its_own_range_and_one_the_batch_does_not_hold_was_not_read(string absent, bool leftOut) =>
        Read("a:10", "a:20", "b:100", "b:200").LeftOut(absent).Should().Be(leftOut);

    [Fact]
    public void An_id_without_a_position_is_never_left_out() =>
        Read("a:10", "unreadable").LeftOut("other").Should().BeFalse();

    [Fact]
    public void A_batch_with_no_readable_id_read_no_position() =>
        Read("unreadable").LeftOut("a:10").Should().BeTrue();
}
