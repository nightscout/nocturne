using FluentAssertions;
using Nocturne.Core.Constants;
using Nocturne.Core.Models;
using Xunit;

namespace Nocturne.Core.Models.Tests;

[Trait("Category", "Unit")]
public class StateSpanStoredTextTests
{
    [Fact]
    public void A_source_and_a_state_are_cut_to_their_columns()
    {
        var span = new StateSpan { Source = new string('s', 80), State = new string('t', 120) };

        span.Source.Should().Be(new string('s', ColumnLengths.StateSpan.Source)).And.Be(StateSpan.StoredSource(new string('s', 80)));
        span.State.Should().Be(new string('t', ColumnLengths.StateSpan.State));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("loop://iPhone")]
    public void A_source_that_fits_is_kept(string? source)
    {
        new StateSpan { Source = source }.Source.Should().Be(source);
        StateSpan.StoredSource(source).Should().Be(source);
    }
}
