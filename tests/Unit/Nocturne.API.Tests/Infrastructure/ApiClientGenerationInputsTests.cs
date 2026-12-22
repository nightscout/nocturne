using System.Xml.Linq;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.API.Tests.Infrastructure;

/// <summary>
/// An incremental API build regenerates what is out of date: a changed API surface reruns every
/// generation step, and a changed <c>remote-codegen.config.ts</c> reruns the remote functions. A step
/// whose input is missing here leaves stale generated code behind a build that reports success.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Category", "Guard")]
public class ApiClientGenerationInputsTests
{
    private const string ClientStamp = "$(IntermediateOutputPath)api-client.stamp";
    private const string RemoteStamp = "$(IntermediateOutputPath)remote-functions.stamp";
    private const string RemoteStep = "GenerateRemoteFunctions";
    private const string LastClientStep = "GenerateKnownOAuthClients";

    private static readonly string ProjectDirectory = Path.Combine(RepoTree.Root, "src", "API", "Nocturne.API");

    private static readonly XDocument Project = XDocument.Load(Path.Combine(ProjectDirectory, "Nocturne.API.csproj"));

    private static XElement Target(string name) =>
        Project.Descendants("Target").Single(target => (string?)target.Attribute("Name") == name);

    private static string[] Files(XElement element, string attribute) =>
        element.Attribute(attribute)!.Value.Split(';');

    [Theory]
    [InlineData("GenerateClient")]
    [InlineData("GenerateZodSchemas")]
    [InlineData(LastClientStep)]
    public void AClientStepRerunsWhenTheApiSurfaceChanges(string step)
    {
        Files(Target(step), "Inputs").Should().BeEquivalentTo("$(TargetRefPath)", "nswag.json");
        Files(Target(step), "Outputs").Should().Equal(ClientStamp);
    }

    [Fact]
    public void TheRemoteFunctionsRerunWhenTheClientOrTheCodegenConfigChanges()
    {
        Files(Target(RemoteStep), "Inputs").Should().BeEquivalentTo(ClientStamp, "$(_RemoteCodegenConfigFile)");
        Files(Target(RemoteStep), "Outputs").Should().Equal(RemoteStamp);

        var config = Project.Descendants("_RemoteCodegenConfigFile").Single().Value
            .Replace("$(MSBuildProjectDirectory)", ProjectDirectory);
        File.Exists(config).Should().BeTrue("MSBuild has to find the config at {0}", config);
    }

    [Fact]
    public void EachStampIsTouchedOnlyByTheLastStepItStandsFor()
    {
        Project.Descendants("Touch")
            .Select(touch => (Step: (string?)touch.Parent!.Attribute("Name"), Stamp: (string?)touch.Attribute("Files")))
            .Should().Equal((LastClientStep, ClientStamp), (RemoteStep, RemoteStamp));

        Project.Descendants("Touch").Should().AllSatisfy(touch =>
        {
            touch.ElementsAfterSelf().Should().BeEmpty("a step that fails must not leave a stamp");
            touch.Attribute("AlwaysCreate")!.Value.Should().Be("true");
        });

        Target(RemoteStep).Attribute("AfterTargets")!.Value.Should().Be("GenerateZodSchemas");
        Target(LastClientStep).Attribute("BeforeTargets")!.Value.Should().Be(RemoteStep);
        Target(LastClientStep).Attribute("AfterTargets")!.Value.Should().Be("GenerateZodSchemas");
    }
}
