using FluentAssertions;
using Nocturne.Core.Models.Alerts;
using Xunit;

namespace Nocturne.Core.Models.Tests.Alerts;

[Trait("Category", "Unit")]
public class AlertSupersessionTests
{
    /// <summary>A rule evaluated before the one that silences it would sound first on a fast drop.</summary>
    [Fact]
    public void A_rule_comes_after_every_rule_above_it_and_the_rest_keep_their_order()
    {
        var (urgent, low, soon, high) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var chain = AlertSupersession.None with
        {
            Supersedes = new Dictionary<Guid, IReadOnlyList<Guid>> { [urgent] = [low], [low] = [soon] },
        };

        chain.Order([soon, high, low, urgent], id => id).Should().Equal(high, urgent, low, soon);
    }

    /// <summary>The rules evaluated after a close in the pass still see which other alerts are open and muted.</summary>
    [Fact]
    public void A_rule_that_closes_leaves_the_others_open_and_muted_as_they_were()
    {
        var (closing, other) = (Guid.NewGuid(), Guid.NewGuid());
        var both = AlertSupersession.None.WithOpened(closing, muted: true).WithOpened(other, muted: true);

        var closed = both.WithClosed(closing);

        closed.Open.Should().Equal(other);
        closed.Muted.Should().Equal(other);
    }
}
