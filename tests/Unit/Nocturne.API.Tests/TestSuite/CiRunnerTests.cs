using System.Text.RegularExpressions;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.API.Tests.TestSuite;

/// <summary>The rules of <see cref="CiRunners"/>, which states their reasons.</summary>
public partial class CiRunnerTests
{
    [Fact]
    [Trait("Category", "Guard")]
    public void TheWorkflowRunsEveryRunner()
    {
        var workflow = File.ReadAllText(Path.Join(RepoTree.Root, ".github", "workflows", "tests.yml"));

        var match = MatrixParts().Match(workflow);

        match.Success.Should().BeTrue("the unit job lists its parts as `part: [api-1, api-2, others]`");
        match.Groups["parts"].Value.Split(',').Select(part => part.Trim())
            .Should().BeEquivalentTo([.. CiRunners.All.Select(runner => $"api-{runner}"), "others"],
                "a runner the matrix leaves out never runs its tests");
    }

    [Fact]
    public void EverySlowClassIsPlacedOnARunner()
    {
        SlowestClassesFirst.Slowest.Select(slow => slow.Runner).Should().OnlyContain(runner => CiRunners.All.Contains(runner));
    }

    [Fact]
    public void ASlowClassRunsWhereItIsPlacedAndAnyOtherOnOneRunner()
    {
        var (slow, runner) = SlowestClassesFirst.Slowest[0];

        CiRunnerTestFramework.RunnersOf(slow, CiRunners.Of).Should().Equal([runner.ToString()]);
        CiRunnerTestFramework.RunnersOf(typeof(CiRunnerTests), CiRunners.Of).Should().ContainSingle()
            .Which.Should().BeOneOf(CiRunners.All.Select(any => any.ToString()));
    }

    [GeneratedRegex(@"^  unit:\s*$.*?^\s+part: \[(?<parts>[^\]]+)\]", RegexOptions.Multiline | RegexOptions.Singleline)]
    private static partial Regex MatrixParts();
}
