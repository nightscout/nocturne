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
    [GeneratedRegex(@"^[^#]*\bdotnet test\s", RegexOptions.CultureInvariant)]
    private static partial Regex TestRun();

    [GeneratedRegex(@"^  DOTNET_TEST_HANG: --blame-hang-timeout (?<minutes>\d+)m\b", RegexOptions.CultureInvariant)]
    private static partial Regex Limit();

    [Fact]
    public void EveryTestRunOfTheWorkflowsStopsBeforeItsJobDoesWhenItHangs()
    {
        var workflows = RepoTree.EnumerateFiles(Path.Combine(RepoTree.Root, ".github"), "*.yml")
            .Select(file => (Name: Path.GetFileName(file), Lines: File.ReadAllLines(file)))
            .Select(file => (file.Name, file.Lines, Runs: file.Lines.Index().Where(line => TestRun().IsMatch(line.Item)).ToList()))
            .Where(file => file.Runs.Count > 0)
            .ToList();

        workflows.Should().NotBeEmpty();
        workflows.SelectMany(file => file.Runs
                .Where(run => !run.Item.Contains(" $DOTNET_TEST_HANG "))
                .Select(run => $"{file.Name}:{run.Index + 1}"))
            .Should().BeEmpty();
        foreach (var file in workflows)
        {
            var limits = file.Lines.Select(line => Limit().Match(line)).Where(match => match.Success).ToList();
            limits.Should().ContainSingle($"{file.Name} sets the variable its test runs pass");
            int.Parse(limits[0].Groups["minutes"].Value).Should()
                .BeInRange(1, 9, "the limit has to stop the run before its job ends, after a slow checkout too")
                .And.BeGreaterThan((int)ContainerStart.Limit.TotalMinutes, "a container that does not start is named first");
        }
    }
}
