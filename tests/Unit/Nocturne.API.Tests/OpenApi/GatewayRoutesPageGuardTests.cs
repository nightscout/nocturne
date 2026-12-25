using System.Text.RegularExpressions;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.API.Tests.OpenApi;

/// <summary>
/// The deployment page lists the paths the gateway sends to the API, and a client author decides from that list what
/// is reachable. The list must match the published routing diagram, which is generated from the AppHost.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Category", "Guard")]
public sealed partial class GatewayRoutesPageGuardTests
{
    private const string ListIntroduction = "The gateway sends these paths directly to `nocturne-api`:";

    /// <summary>Routed, but a published API runs outside Development and has no controller for it.</summary>
    private const string DevOnly = "/api/v4/dev-only";

    private static readonly string Docs = Path.Combine(RepoTree.Root, "docs");

    [GeneratedRegex("""^\s*gateway -->\|"(?<routes>[^"]+)"\| nocturne_api\s*$""", RegexOptions.Multiline)]
    private static partial Regex RoutesToTheApi();

    [GeneratedRegex("`(?<path>/[^`]*)`")]
    private static partial Regex QuotedPath();

    private static List<string> RoutedPaths() =>
        [.. RoutesToTheApi().Matches(File.ReadAllText(Path.Combine(Docs, "diagrams", "published-routing.mmd")))
            .SelectMany(edge => edge.Groups["routes"].Value.Split(@"\n"))
            .Select(route => route.Replace("/{**catch-all}", "", StringComparison.Ordinal))
            .Distinct(StringComparer.Ordinal)];

    private static List<string> ListedPaths() =>
        [.. File.ReadAllLines(Path.Combine(Docs, "api-descriptions", "nocturne", "architecture", "arch-deployment.md"))
            .SkipWhile(line => line != ListIntroduction)
            .Skip(1)
            .SkipWhile(string.IsNullOrWhiteSpace)
            .TakeWhile(line => line.StartsWith("- ", StringComparison.Ordinal))
            .SelectMany(line => QuotedPath().Matches(line))
            .Select(path => path.Groups["path"].Value)];

    [Fact]
    public void TheDeploymentPageListsEveryPathTheGatewaySendsToTheApi()
    {
        var routed = RoutedPaths();

        routed.Should().Contain(DevOnly, "the page leaves out this route only while the gateway has it");
        ListedPaths().Should().BeEquivalentTo(routed.Where(path => path != DevOnly));
    }
}
