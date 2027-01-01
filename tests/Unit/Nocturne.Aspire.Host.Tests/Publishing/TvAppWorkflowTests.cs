using System.Xml.Linq;
using FluentAssertions;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;
using YamlDotNet.RepresentationModel;

namespace Nocturne.Aspire.Host.Tests.Publishing;

/// <summary>The Samsung TV app in CI: <c>tv-app.yml</c> builds it, and <c>docker-publish.yml</c> attaches it to a release.</summary>
[Trait("Category", "Unit")]
[Trait("Category", "Guard")]
public class TvAppWorkflowTests
{
    [Fact]
    public void AReleaseDoesNotWaitForTheTvApp()
    {
        var jobs = ((YamlMappingNode)Workflow("docker-publish.yml")["jobs"]).Children
            .ToDictionary(job => ComposeYaml.Text(job.Key)!, job => Needs((YamlMappingNode)job.Value));

        jobs["tv-app"].Should().BeEmpty();
        jobs["tv-app-release"].Should().BeEquivalentTo("create-release", "tv-app");
        jobs.Where(job => job.Key != "tv-app-release" && job.Value.Any(need => need.StartsWith("tv-app", StringComparison.Ordinal)))
            .Select(job => job.Key)
            .Should().BeEmpty("a job that needs the TV app does not run when its build fails");
    }

    [Fact]
    public void APullRequestThatChangesAFileOfTheTvAppBuildsIt()
    {
        var paths = ((YamlSequenceNode)Workflow("tv-app.yml")["on"]["pull_request"]["paths"]).Children
            .Select(path => ComposeYaml.Text(path)!).ToList();
        paths.Should().Contain("src/Tv/**");

        var projects = RepoTree.EnumerateFiles(Path.Combine(RepoTree.Root, "src", "Tv"), "*.csproj").ToList();
        projects.Should().HaveCount(2);
        var outside = projects
            .SelectMany(project => XDocument.Load(project).Descendants()
                .Where(item => item.Name.LocalName is "Compile" or "ProjectReference")
                .Select(item => Path.GetFullPath(item.Attribute("Include")!.Value.Replace('\\', '/'), Path.GetDirectoryName(project)!)))
            .Select(file => Path.GetRelativePath(RepoTree.Root, file).Replace('\\', '/'))
            .Where(file => !file.StartsWith("src/Tv/", StringComparison.Ordinal))
            .ToList();
        outside.Should().NotBeEmpty();
        outside.Should().BeSubsetOf(paths, "tv-app.yml is the only build of the app in CI");
    }

    private static YamlMappingNode Workflow(string name) =>
        ComposeYaml.Root(File.ReadAllText(Path.Combine(RepoTree.Root, ".github", "workflows", name)));

    private static IReadOnlyList<string> Needs(YamlMappingNode job) =>
        !job.Children.TryGetValue("needs", out var needs) ? []
        : needs is YamlSequenceNode list ? [.. list.Children.Select(need => ComposeYaml.Text(need)!)]
        : [ComposeYaml.Text(needs)!];
}
