using System.Text.RegularExpressions;
using FluentAssertions;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;

namespace Nocturne.Aspire.Host.Tests;

/// <summary>
/// A resource the AppHost declares with <c>AddDockerfile</c> builds a Dockerfile the checkout has. The
/// context is <c>solutionRoot</c> or a <c>Path.Combine</c> of it, and the Dockerfile is the named path
/// under the context, or <c>Dockerfile</c> when none is named.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Category", "Guard")]
public partial class DockerfileResourceTests
{
    private const string Source = "src/Aspire/Nocturne.Aspire.Host/Program.cs";

    [GeneratedRegex(
        """\.AddDockerfile\(\s*[^,]+,\s*(?<context>solutionRoot|Path\.Combine\(solutionRoot(?:,\s*"[^"]+")*\s*\))\s*(?:,\s*"(?<file>[^"]+)")?\s*\)""",
        RegexOptions.CultureInvariant)]
    private static partial Regex AddDockerfileCall();

    [GeneratedRegex("\"([^\"]+)\"", RegexOptions.CultureInvariant)]
    private static partial Regex Quoted();

    internal static IEnumerable<(string Call, string Dockerfile)> Dockerfiles(string source, string root)
        => AddDockerfileCall().Matches(source).Select(match =>
        {
            var context = Quoted().Matches(match.Groups["context"].Value).Select(segment => segment.Groups[1].Value);
            var file = match.Groups["file"].Success ? match.Groups["file"].Value : "Dockerfile";
            return (match.Value, Path.Combine([root, .. context, file]));
        });

    [Fact]
    public void EveryDockerfileResourceBuildsAFileTheCheckoutHas()
    {
        var source = File.ReadAllText(Path.Combine(RepoTree.Root, Source));
        var calls = source.Split("AddDockerfile(").Length - 1;
        var found = Dockerfiles(source, RepoTree.Root).ToList();

        found.Should().HaveCount(calls, $"{Source} declares each AddDockerfile with a context this guard can read");
        found.Where(call => !File.Exists(call.Dockerfile))
            .Select(call => $"{call.Call} builds {Path.GetRelativePath(RepoTree.Root, call.Dockerfile)}, which does not exist")
            .Should().BeEmpty();
    }

    [Theory]
    [InlineData(".AddDockerfile(name, solutionRoot, \"Dockerfile.web\")", "Dockerfile.web")]
    [InlineData(".AddDockerfile(name, solutionRoot)", "Dockerfile")]
    [InlineData(".AddDockerfile(name, Path.Combine(solutionRoot, \"src\", \"Web\"))", "src/Web/Dockerfile")]
    public void ADockerfileResourceNamesItsFile(string call, string relative)
        => Dockerfiles(call, "/r").Should().ContainSingle().Which.Dockerfile
            .Should().Be(Path.Combine(["/r", .. relative.Split('/')]));
}
