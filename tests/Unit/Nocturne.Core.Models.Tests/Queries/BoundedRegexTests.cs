using System.Text.RegularExpressions;
using FluentAssertions;
using Nocturne.Core.Models.Queries;
using Xunit;

namespace Nocturne.Core.Models.Tests.Queries;

public class BoundedRegexTests
{
    [Fact]
    public void ASpentBudget_StopsEveryLaterMatch()
    {
        var regex = BoundedRegex.Create("^a", RegexOptions.None, budget: TimeSpan.Zero);

        regex.IsMatch("abc").Should().BeTrue();
        regex.IsMatch("abc").Should().BeFalse();
        regex.Abandoned.Should().BeTrue();
    }

    [Fact]
    public void TheBudgetIsSharedAcrossRows()
    {
        var regex = BoundedRegex.Create("^a", RegexOptions.None, budget: TimeSpan.FromMilliseconds(100));

        for (var row = 0; row < 50_000_000 && !regex.Abandoned; row++)
            regex.IsMatch("abc");

        regex.Abandoned.Should().BeTrue("no row costs the budget alone, and all of them do");
        regex.IsMatch("abc").Should().BeFalse();
    }

    [Fact]
    public void AnOrdinaryPattern_MatchesAcrossManyRows()
    {
        var regex = BoundedRegex.Create("^2015-04.*T1[34]");

        for (var i = 0; i < 10_000; i++)
            regex.IsMatch("2015-04-02T13:05:00.000Z").Should().BeTrue();
        regex.IsMatch("2015-05-02T13:05:00.000Z").Should().BeFalse();
        regex.Abandoned.Should().BeFalse();
    }
}
