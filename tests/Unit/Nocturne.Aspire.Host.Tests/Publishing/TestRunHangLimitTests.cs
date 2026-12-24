using System.Text.RegularExpressions;
using FluentAssertions;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;

namespace Nocturne.Aspire.Host.Tests.Publishing;

/// <summary>
/// Every <c>dotnet test</c> of the workflows passes <c>DOTNET_TEST_HANG</c>, whose comment in
/// <c>tests.yml</c> says why.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Category", "Guard")]
public partial class TestRunHangLimitTests
{
    [GeneratedRegex(@"^\s*(run:\s*)?dotnet test\b", RegexOptions.CultureInvariant)]
    private static partial Regex TestRun();

    [GeneratedRegex(@"^  DOTNET_TEST_HANG: --blame-hang-timeout (?<minutes>\d+)m\b", RegexOptions.CultureInvariant | RegexOptions.Multiline)]
    private static partial Regex Limit();

    [Fact]
    public void EveryTestRunOfTheWorkflowsStopsWhenItHangs()
    {
        var runs = RepoTree.EnumerateFiles(Path.Combine(RepoTree.Root, ".github"), "*.yml")
            .SelectMany(file => File.ReadAllLines(file)
                .Select((text, index) => (Text: text, Place: $"{Path.GetFileName(file)}:{index + 1}")))
            .Where(line => TestRun().IsMatch(line.Text))
            .ToList();

        runs.Should().NotBeEmpty();
        runs.Where(run => !run.Text.Contains(" $DOTNET_TEST_HANG ")).Select(run => run.Place).Should().BeEmpty();
    }

    [Fact]
    public void TheLimitIsShorterThanAnyJobThatTests()
    {
        var workflow = File.ReadAllText(Path.Combine(RepoTree.Root, ".github/workflows/tests.yml"));

        var limit = Limit().Match(workflow);

        limit.Success.Should().BeTrue();
        int.Parse(limit.Groups["minutes"].Value).Should().BeInRange(1, 5, "the shortest of those jobs ends after 10 minutes");
    }
}
