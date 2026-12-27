using FluentAssertions;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;
using YamlDotNet.RepresentationModel;

namespace Nocturne.Aspire.Host.Tests.Publishing;

/// <summary>
/// The jobs leave time for a checkout that is slow but moves, as <c>GIT_HTTP_LOW_SPEED_LIMIT</c> in <c>tests.yml</c>
/// explains. A sparse checkout is left out: it downloads only the files it names. How long a job works after its
/// checkout is not known here: a job that works for more than <see cref="MinutesForTheJobItself"/> needs a longer limit
/// than this asks for.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Category", "Guard")]
public class CheckoutLimitTests
{
    private const double ShallowFetchBytes = 88_000_000;
    private const int MinutesForTheJobItself = 5;

    private static readonly IReadOnlyList<(string Name, YamlMappingNode Root)> Workflows =
        [.. RepoTree.EnumerateFiles(Path.Combine(RepoTree.Root, ".github", "workflows"), "*.yml")
            .Select(file => (Name: Path.GetFileName(file), Root: ComposeYaml.Root(File.ReadAllText(file))))];

    private static readonly IReadOnlyList<(string Name, YamlMappingNode Root)> QueueWorkflows =
        [.. Workflows.Where(file => file.Root["on"] is YamlMappingNode on && on.Children.ContainsKey("merge_group"))];

    private static double ShortestLimit =>
        ShallowFetchBytes / int.Parse(Env(QueueWorkflows[0].Root, "GIT_HTTP_LOW_SPEED_LIMIT")!) / 60 + MinutesForTheJobItself;

    [Fact]
    public void TheWorkflowsOfTheMergeQueueShareOneSpeedLimit()
    {
        QueueWorkflows.Should().HaveCountGreaterThan(1);
        QueueWorkflows.Select(file => (Env(file.Root, "GIT_HTTP_LOW_SPEED_LIMIT"), Env(file.Root, "GIT_HTTP_LOW_SPEED_TIME")))
            .Distinct().Should().ContainSingle().Which.Item2.Should().Be("60");
    }

    [Fact]
    public void EveryJobThatChecksOutOutlastsACheckoutAtTheSpeedLimit()
    {
        var jobs = Workflows
            .SelectMany(file => ((YamlMappingNode)file.Root["jobs"]).Children
                .Select(job => (Name: $"{file.Name}: {job.Key}", Job: (YamlMappingNode)job.Value)))
            .Where(job => Checkouts(job.Job).Any(step => !Has(step, "sparse-checkout")))
            .ToList();

        jobs.Should().HaveCountGreaterThan(40);
        jobs.Where(job => job.Job.Children.TryGetValue("timeout-minutes", out var limit)
                && !(int.TryParse(ComposeYaml.Text(limit), out var minutes) && minutes >= ShortestLimit))
            .Select(job => job.Name)
            .Should().BeEmpty("a job limit is a plain number of minutes, and leaves time for a checkout at the lowest speed the merge queue lets run");
    }

    /// <summary>The full history is more than five times the shallow fetch, so its checkout does not fit in a job.</summary>
    [Fact]
    public void NoCheckoutFetchesTheHistoryWithItsContents() =>
        Workflows
            .SelectMany(file => ((YamlMappingNode)file.Root["jobs"]).Children
                .Where(job => Checkouts((YamlMappingNode)job.Value).Any(step => Has(step, "fetch-depth")))
                .Select(job => $"{file.Name}: {job.Key}"))
            .Should().BeEmpty(".github/scripts/fetch-history.sh fetches the commits without the old file contents");

    private static bool Has(YamlMappingNode step, string input) =>
        step.Children.TryGetValue("with", out var with) && ((YamlMappingNode)with).Children.ContainsKey(input);

    private static string? Env(YamlMappingNode workflow, string name) =>
        workflow.Children.TryGetValue("env", out var env) && ((YamlMappingNode)env).Children.TryGetValue(name, out var value)
            ? ComposeYaml.Text(value)
            : null;

    private static IEnumerable<YamlMappingNode> Checkouts(YamlMappingNode job) =>
        job.Children.TryGetValue("steps", out var steps)
            ? ((YamlSequenceNode)steps).Children.OfType<YamlMappingNode>()
                .Where(step => step.Children.TryGetValue("uses", out var uses)
                    && ComposeYaml.Text(uses)!.StartsWith("actions/checkout@", StringComparison.Ordinal))
            : [];
}
