using System.Text.RegularExpressions;
using FluentAssertions;
using Nocturne.Tests.Shared.Infrastructure;
using YamlDotNet.RepresentationModel;
using Xunit;
using static Nocturne.Aspire.Host.Tests.Publishing.ComposeYaml;

namespace Nocturne.Aspire.Host.Tests.Publishing;

/// <summary>
/// The Helm chart has no gateway: its Ingress splits the paths between the API and the web app, and the
/// split has to be the one of the gateway in the Compose bundle.
/// </summary>
/// <remarks>
/// But for the routes the gateway takes only from requests without a cookie: an Ingress matches no header, and the web app
/// forwards those paths itself.
/// </remarks>
[Trait("Category", "Unit")]
[Trait("Category", "Guard")]
public class HelmIngressPathsTests
{
    // Exists only when the API runs in Development, which the chart never does.
    private const string DevOnly = "/api/v4/dev-only";

    [Fact]
    public void TheIngressSendsTheApiThePathsThatTheGatewaySendsIt()
    {
        var gateway = Service(Read("deploy", "docker-compose", "docker-compose.yaml"), "gateway");
        var environment = ((YamlMappingNode)gateway["environment"]).Children
            .ToDictionary(entry => Text(entry.Key)!, entry => Text(entry.Value)!);
        var toTheApi = environment
            .Where(entry => entry.Key.EndsWith("__MATCH__PATH", StringComparison.Ordinal)
                && environment[entry.Key.Replace("__MATCH__PATH", "__CLUSTERID")] == "cluster_nocturne-api"
                && environment.GetValueOrDefault(entry.Key.Replace("__MATCH__PATH", "__MATCH__HEADERS__0__NAME")) != "Cookie")
            .Select(entry => Regex.Replace(entry.Value, @"/\{\*\*[^}]+\}$", ""))
            .Distinct()
            .ToList();
        toTheApi.Should().Contain(DevOnly);

        var helper = Regex.Match(
            Read("deploy", "helm", "nocturne", "templates", "_helpers.tpl"),
            @"define ""nocturne\.ingress\.apiPaths"" -\}\}\s+(?<paths>[^{]+)\{\{- end");
        var inTheChart = helper.Groups["paths"].Value.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        inTheChart.Should().BeEquivalentTo(toTheApi.Where(path => path != DevOnly));
    }

    private static string Read(params string[] path)
        => File.ReadAllText(Path.Combine([RepoTree.Root, .. path]));
}
