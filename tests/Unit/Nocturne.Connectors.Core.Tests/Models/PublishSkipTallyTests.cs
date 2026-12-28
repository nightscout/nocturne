using FluentAssertions;
using Nocturne.Connectors.Core.Models;
using Xunit;

namespace Nocturne.Connectors.Core.Tests.Models;

[Trait("Category", "Unit")]
public class PublishSkipTallyTests
{
    [Fact]
    public void HeldByAnotherSource_SumsWhatIsAdded()
    {
        var tally = new PublishSkipTally();

        tally.AddHeldByAnotherSource(2);
        tally.AddHeldByAnotherSource(1);

        tally.HeldByAnotherSource.Should().Be(3);
    }
}
