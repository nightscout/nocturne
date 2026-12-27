using System.Reflection;
using System.Text.RegularExpressions;
using FluentAssertions;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;
using YamlDotNet.RepresentationModel;

namespace Nocturne.Aspire.Host.Tests.Publishing;

/// <summary>The jobs that start containers pull the images of <see cref="TestImages"/> before their tests run.</summary>
[Trait("Category", "Unit")]
[Trait("Category", "Guard")]
public partial class TestImagePullTests
{
    private const string Script = ".github/scripts/pull-test-images.sh";

    private static readonly IReadOnlyList<string> All =
        [.. typeof(TestImages).GetFields(BindingFlags.Public | BindingFlags.Static).Select(field => (string)field.GetRawConstantValue()!)];

    public static TheoryData<string, string[]> Jobs => new()
    {
        { "integration-db", [TestImages.Postgres] },
        { "integration-api", [.. All] },
        { "integration-api-quarantine", [.. All] },
    };

    [GeneratedRegex(@"\.github/scripts/pull-test-images\.sh start(?<images>(?:[ \t]+(?:\\\n\s*)?[^\s\\]+)+)", RegexOptions.CultureInvariant)]
    private static partial Regex Start();

    /// <summary>A whole string that is an image with its tag, given to a container builder.</summary>
    [GeneratedRegex(@"new \w*Builder\(\s*""(?<image>[a-z][\w./-]*:[\w][\w.-]*)""", RegexOptions.CultureInvariant)]
    private static partial Regex BuiltFromAName();

    [Theory]
    [MemberData(nameof(Jobs))]
    public void TheJobPullsItsImagesBeforeItsTestsRun(string job, string[] images)
    {
        var workflow = ComposeYaml.Root(File.ReadAllText(Path.Combine(RepoTree.Root, ".github", "workflows", "tests.yml")));
        var steps = (YamlSequenceNode)((YamlMappingNode)((YamlMappingNode)workflow["jobs"])[job])["steps"];
        var commands = string.Join('\n', steps.Children.OfType<YamlMappingNode>()
            .Select(step => step.Children.TryGetValue("run", out var run) ? ComposeYaml.Text(run) : null));

        var start = Start().Matches(commands).Should().ContainSingle().Subject;
        start.Groups["images"].Value.Split((char[])[' ', '\t', '\n', '\\'], StringSplitOptions.RemoveEmptyEntries)
            .Should().BeEquivalentTo(images);
        var ended = commands.IndexOf($"{Script} wait", start.Index, StringComparison.Ordinal);
        ended.Should().BePositive();
        commands.IndexOf("dotnet test ", StringComparison.Ordinal).Should().BeGreaterThan(ended);
    }

    [Fact]
    public void NoTestNamesAnImageItself()
    {
        var repositories = string.Join('|', All.Select(image => Regex.Escape(image[..image.IndexOf(':')])).Distinct());
        var named = new Regex($@"(?<!\\)""(?<image>(?:{repositories}):[\w.-]+)""", RegexOptions.CultureInvariant);
        var files = RepoTree.EnumerateFiles(Path.Combine(RepoTree.Root, "tests"), "*.cs")
            .Where(file => Path.GetFileName(file) != "TestImages.cs")
            .Select(file => (Name: Path.GetRelativePath(RepoTree.Root, file), Text: File.ReadAllText(file)))
            .ToList();

        files.Should().Contain(file => file.Text.Contains("TestImages.Postgres"));
        files.SelectMany(file => named.Matches(file.Text).Concat(BuiltFromAName().Matches(file.Text))
                .Select(match => $"{file.Name}: {match.Groups["image"].Value}"))
            .Should().BeEmpty("an image that TestImages does not name is not pulled before the tests");
    }
}
