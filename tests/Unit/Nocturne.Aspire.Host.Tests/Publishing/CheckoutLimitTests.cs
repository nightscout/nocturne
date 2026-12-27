using FluentAssertions;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;
using YamlDotNet.RepresentationModel;

namespace Nocturne.Aspire.Host.Tests.Publishing;

/// <summary>
/// The jobs of the merge queue leave time for a checkout that is slow but moves, as <c>GIT_HTTP_LOW_SPEED_LIMIT</c>
/// in <c>tests.yml</c> explains. How long a job works after its checkout is not known here: a job that
/// works for more than <see cref="MinutesForTheJobItself"/> needs a longer limit than this asks for.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Category", "Guard")]
public class CheckoutLimitTests
{
    private const double ShallowFetchBytes = 88_000_000;
    private const int MinutesForTheJobItself = 5;

    private static readonly IReadOnlyList<(string Name, YamlMappingNode Root)> QueueWorkflows =
        [.. RepoTree.EnumerateFiles(Path.Combine(RepoTree.Root, ".github", "workflows"), "*.yml")
            .Select(file => (Name: Path.GetFileName(file), Root: ComposeYaml.Root(File.ReadAllText(file))))
            .Where(file => file.Root["on"] is YamlMappingNode on && on.Children.ContainsKey("merge_group"))];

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
        var jobs = QueueWorkflows
            .SelectMany(file => ((YamlMappingNode)file.Root["jobs"]).Children
                .Select(job => (Name: $"{file.Name}: {job.Key}", Job: (YamlMappingNode)job.Value, file.Root)))
            .Where(job => ChecksOut(job.Job))
            .ToList();

        jobs.Should().HaveCountGreaterThan(20);
        jobs.Where(job => job.Job.Children.TryGetValue("timeout-minutes", out var limit)
                && !(int.TryParse(ComposeYaml.Text(limit), out var minutes) && minutes >= ShortestLimit(job.Root)))
            .Select(job => job.Name)
            .Should().BeEmpty("a job limit is a plain number of minutes, and leaves time for the slowest checkout that git lets run");
    }

    /// <summary>The full history is more than five times the shallow fetch, so its checkout does not fit in a job.</summary>
    [Fact]
    public void NoCheckoutFetchesTheHistoryWithItsContents() =>
        QueueWorkflows
            .SelectMany(file => ((YamlMappingNode)file.Root["jobs"]).Children
                .Where(job => Checkouts((YamlMappingNode)job.Value).Any(step =>
                    step.Children.TryGetValue("with", out var with) && ((YamlMappingNode)with).Children.ContainsKey("fetch-depth")))
                .Select(job => $"{file.Name}: {job.Key}"))
            .Should().BeEmpty("the History step of the coverage job fetches the commits without the old file contents");

    private static double ShortestLimit(YamlMappingNode workflow) =>
        ShallowFetchBytes / int.Parse(Env(workflow, "GIT_HTTP_LOW_SPEED_LIMIT")!) / 60 + MinutesForTheJobItself;

    private static string? Env(YamlMappingNode workflow, string name) =>
        workflow.Children.TryGetValue("env", out var env) && ((YamlMappingNode)env).Children.TryGetValue(name, out var value)
            ? ComposeYaml.Text(value)
            : null;

    private static bool ChecksOut(YamlMappingNode job) => Checkouts(job).Any();

    private static IEnumerable<YamlMappingNode> Checkouts(YamlMappingNode job) =>
        job.Children.TryGetValue("steps", out var steps)
            ? ((YamlSequenceNode)steps).Children.OfType<YamlMappingNode>()
                .Where(step => step.Children.TryGetValue("uses", out var uses)
                    && ComposeYaml.Text(uses)!.StartsWith("actions/checkout@", StringComparison.Ordinal))
            : [];
}
