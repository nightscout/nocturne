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
        var regex = BoundedRegex.Create("^a", RegexOptions.None, new RegexBudget(TimeSpan.Zero));

        regex.IsMatch("abc").Should().BeFalse();
        regex.Abandoned.Should().BeTrue();
    }

    [Fact]
    public void TheBudgetIsSharedAcrossRows()
    {
        var regex = BoundedRegex.Create(".*a[ab]{200}c", RegexOptions.None, new RegexBudget(TimeSpan.FromMilliseconds(50)));
        var random = new Random(1);
        var row = new string(Enumerable.Range(0, 2_000).Select(_ => random.Next(2) == 0 ? 'a' : 'b').ToArray());

        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        for (var i = 0; i < 2_000; i++)
            regex.IsMatch(row);

        stopwatch.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(2));
        regex.Abandoned.Should().BeTrue();
        regex.IsMatch(row + "c").Should().BeFalse();
    }

    [Fact]
    public void AnOrdinaryPattern_MatchesAcrossManyRows()
    {
        // The budget is elapsed time, so a machine that pauses the process spends it. That can end one run, not each.
        Enumerable.Range(0, 20).Any(_ => EveryRowIsJudged()).Should().BeTrue();

        static bool EveryRowIsJudged()
        {
            var regex = BoundedRegex.Create("^2015-04.*T1[34]");
            var matched = Enumerable.Range(0, 10_000).Count(_ => regex.IsMatch("2015-04-02T13:05:00.000Z"));
            var other = regex.IsMatch("2015-05-02T13:05:00.000Z");
            if (regex.Abandoned)
                return false;

            matched.Should().Be(10_000);
            other.Should().BeFalse();
            return true;
        }
    }

    [Fact]
    public void PatternsMadeWithOneBudget_SpendItTogether()
    {
        var budget = new RegexBudget(TimeSpan.FromMilliseconds(50));
        var slow = BoundedRegex.Create(".*a[ab]{200}c", RegexOptions.None, budget);
        var random = new Random(1);
        var row = new string(Enumerable.Range(0, 2_000).Select(_ => random.Next(2) == 0 ? 'a' : 'b').ToArray());
        while (!slow.Abandoned)
            slow.IsMatch(row);

        BoundedRegex.Create("^a", RegexOptions.None, budget).IsMatch("abc").Should().BeFalse();
        Enumerable.Range(0, 20).Any(_ => BoundedRegex.Create("^a").IsMatch("abc")).Should().BeTrue("a pattern made without it has its own");
    }
}
