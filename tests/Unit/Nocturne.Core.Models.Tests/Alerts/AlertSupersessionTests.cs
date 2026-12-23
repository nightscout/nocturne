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
}
