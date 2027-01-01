using System.Text.RegularExpressions;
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
        var files = new HashSet<string>();
        foreach (var project in projects.Append(Path.Combine(RepoTree.Root, "src", "Directory.Build.props")))
            AddWithWhatItNames(project, files);

        files.Should().Contain(["src/Core/Nocturne.Core.Constants/GlucoseConstants.cs", "src/DoubleRoundingBan.props", "src/BannedSymbols.Rounding.txt"]);
        files.Where(file => !paths.Any(path => Matches(path, file)))
            .Should().BeEmpty("tv-app.yml is the only build of the app in CI");
    }

    [Fact]
    public void TheReleaseAttachesWhatTheBuildKept()
    {
        var release = (YamlMappingNode)Workflow("docker-publish.yml")["jobs"];
        ComposeYaml.Text(release["tv-app"]["uses"]).Should().Be("./.github/workflows/tv-app.yml");

        var kept = Step((YamlMappingNode)Workflow("tv-app.yml")["jobs"]["build"], "actions/upload-artifact@");
        var attached = Step((YamlMappingNode)release["tv-app-release"], "actions/download-artifact@");
        ComposeYaml.Text(attached["with"]["name"]).Should().Be(ComposeYaml.Text(kept["with"]["name"]));
    }

    /// <summary>The project file or props file, and each file of the repository that it compiles, imports or hands to an analyzer.</summary>
    private static void AddWithWhatItNames(string file, HashSet<string> files)
    {
        if (!files.Add(Path.GetRelativePath(RepoTree.Root, file).Replace('\\', '/')) || Path.GetExtension(file) is not (".csproj" or ".props"))
            return;

        var folder = Path.GetDirectoryName(file)!;
        foreach (var item in XDocument.Load(file).Descendants())
        {
            var named = item.Name.LocalName switch
            {
                "Compile" or "ProjectReference" or "AdditionalFiles" => item.Attribute("Include"),
                "Import" when item.Attribute("Sdk") is null => item.Attribute("Project"),
                _ => null,
            };
            if (named is not null)
                AddWithWhatItNames(Path.GetFullPath(named.Value.Replace("$(MSBuildThisFileDirectory)", "").Replace('\\', '/'), folder), files);
        }
    }

    /// <summary>As GitHub reads a path filter: <c>**</c> is any text, and <c>*</c> stays within one folder.</summary>
    private static bool Matches(string path, string file) =>
        Regex.IsMatch(file, $"^{Regex.Escape(path).Replace(@"\*\*", ".*").Replace(@"\*", "[^/]*")}$");

    private static YamlMappingNode Step(YamlMappingNode job, string action) =>
        ((YamlSequenceNode)job["steps"]).Children.OfType<YamlMappingNode>()
            .Single(step => step.Children.TryGetValue("uses", out var uses) && ComposeYaml.Text(uses)!.StartsWith(action, StringComparison.Ordinal));

    private static YamlMappingNode Workflow(string name) =>
        ComposeYaml.Root(File.ReadAllText(Path.Combine(RepoTree.Root, ".github", "workflows", name)));

    private static IReadOnlyList<string> Needs(YamlMappingNode job) =>
        !job.Children.TryGetValue("needs", out var needs) ? []
        : needs is YamlSequenceNode list ? [.. list.Children.Select(need => ComposeYaml.Text(need)!)]
        : [ComposeYaml.Text(needs)!];
}
