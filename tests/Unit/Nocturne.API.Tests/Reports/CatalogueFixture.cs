using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.API.Tests.Reports;

/// <summary>
/// The catalogue the custom report workspace's web tests load (<c>catalogue.fixture.json</c>): what the API
/// serves a member who may read every dataset, in mg/dL, trimmed to what the workspace reads. It is written
/// only from here, and <see cref="CatalogueFixtureTests"/> fails when the committed file differs.
/// </summary>
internal static class CatalogueFixture
{
    internal const string UpdateVariable = "NOCTURNE_UPDATE_FIXTURES";

    internal static readonly string Path = System.IO.Path.Combine(
        RepoTree.Root, "src", "Web", "packages", "app", "src", "lib", "components", "reports", "custom", "workspace", "catalogue.fixture.json");

    /// <summary>The datasets whose parameter schemas the web tests read; every other dataset's are left empty.</summary>
    private static readonly string[] DatasetsWithParameters = ["event_response", "period_comparison"];

    private static readonly JsonSerializerOptions Wire = new(JsonSerializerDefaults.Web);

    private static readonly JsonSerializerOptions File = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        IndentSize = 1,
        NewLine = "\n",
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    internal static string Render()
    {
        var catalogue = JsonSerializer.SerializeToNode(ReportCatalogueTests.Catalogue(false, ReportCatalogueTests.AllScopes), Wire)!.AsObject();

        catalogue["panelKinds"] = new JsonArray();
        catalogue["flagFacts"] = new JsonArray();
        foreach (var op in catalogue["ops"]!.AsArray().Select(o => o!.AsObject()))
        {
            op["description"] = "";
            op["parameters"] = new JsonObject();
        }
        foreach (var dataset in catalogue["datasets"]!.AsArray().Select(d => d!.AsObject()))
        {
            dataset["description"] = "";
            if (!DatasetsWithParameters.Contains(dataset["name"]!.GetValue<string>()))
                dataset["parameters"] = new JsonObject();
            foreach (var field in dataset["fields"]!.AsArray())
                field!["description"] = "";
        }

        return catalogue.ToJsonString(File) + "\n";
    }
}
