using System.Runtime;
using System.Text.RegularExpressions;
using FluentAssertions;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;

namespace Nocturne.API.Tests.Integration.Infrastructure;

/// <summary>The rules of <see cref="CiRunners"/>, which states their reasons.</summary>
public partial class CiRunnerTests
{
    [Fact]
    public void EveryShardRunsOnARunner()
    {
        string[] shards = [.. ApiIntegrationShards.All, .. ParityShards.All];

        CiRunners.ByCollection.Keys.Should().BeEquivalentTo(shards,
            "every shard is placed on a runner, and nothing else is: an unnamed collection runs on the default");
        CiRunners.ByCollection.Values.Should().OnlyContain(runner => CiRunners.All.Contains(runner));
        CiRunners.All.Should().Contain(CiRunners.Default);
    }

    [Fact]
    public void EveryRunnerRunsAPIShards()
    {
        CiRunners.All.Should().OnlyContain(
            runner => ApiIntegrationShards.All.Any(shard => CiRunners.ByCollection[shard] == runner),
            "a runner with no API shard pays a runner's startup for little of the suite");
    }

    [Fact]
    public void TheWorkflowRunsEveryRunner()
    {
        var workflow = File.ReadAllText(Path.Join(RepoTree.Root, ".github", "workflows", "tests.yml"));

        var match = MatrixRunners().Match(workflow);

        match.Success.Should().BeTrue("the integration-api job lists its runners as `runner: [1, 2, 3, 4]`");
        match.Groups["runners"].Value.Split(',').Select(runner => int.Parse(runner.Trim()))
            .Should().BeEquivalentTo(CiRunners.All, "a runner the matrix leaves out never runs its tests");
    }

    [Fact]
    public void TheCoverageJobExpectsTheReportOfEveryRunner()
    {
        var workflow = File.ReadAllText(Path.Join(RepoTree.Root, ".github", "workflows", "tests.yml"));

        ExpectedReports().Matches(workflow).Select(match => int.Parse(match.Groups["runner"].Value))
            .Should().BeEquivalentTo(CiRunners.All, "a report the list leaves out can go missing without a warning");
    }

    [Fact]
    public void TheSuiteRunsOnTheServerGarbageCollector()
    {
        GCSettings.IsServerGC.Should().BeTrue("the project file asks for it, which the test host has to take over");
    }

    [Fact]
    public void EachTestCarriesItsCollectionsRunner()
    {
        foreach (var (collection, runner) in CiRunners.ByCollection)
        {
            var type = typeof(CiRunnerTests).Assembly.GetTypes()
                .First(candidate => !candidate.IsAbstract && CollectionOf(candidate) == collection);

            CiRunnerTestFramework.RunnersOf(type, CiRunners.Of).Should().Equal([runner.ToString()], "{0} is in {1}", type.Name, collection);
        }

        CiRunnerTestFramework.RunnersOf(typeof(CiRunnerTests), CiRunners.Of).Should().Equal([CiRunners.Default.ToString()],
            "a class in no shard runs on the default runner");
    }

    private static string? CollectionOf(Type type) =>
        type.GetCustomAttributesData()
            .Where(data => data.AttributeType == typeof(CollectionAttribute))
            .Select(data => (string?)data.ConstructorArguments[0].Value)
            .SingleOrDefault();

    [GeneratedRegex(@"^  integration-api:\s*$.*?^\s+runner: \[(?<runners>[\d, ]+)\]", RegexOptions.Multiline | RegexOptions.Singleline)]
    private static partial Regex MatrixRunners();

    [GeneratedRegex(@"(?<= )integration-api-(?<runner>\d+)(?=[ ;])")]
    private static partial Regex ExpectedReports();
}
