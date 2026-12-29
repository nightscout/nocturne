using System.Text.Json;
using System.Xml.Linq;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.API.Tests.Infrastructure;

/// <summary>
/// An incremental API build regenerates what is out of date and nothing else: each generation step
/// reruns for its own generator, for a file it wrote that is missing, and after the step whose output
/// it reads. A step whose input is missing here leaves stale generated code behind a build that
/// reports success; one that shares a stamp with another reruns on every build or not at all.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Category", "Guard")]
public class ApiClientGenerationInputsTests
{
    private const string ClientStep = "GenerateClient";
    private const string ZodStep = "GenerateZodSchemas";
    private const string ConstantsStep = "GenerateApiConstants";
    private const string RemoteStep = "GenerateRemoteFunctions";
    private const string InvalidateStep = "InvalidateApiClientStamps";

    private const string ClientStamp = "$(IntermediateOutputPath)api-client.stamp";
    private const string ZodStamp = "$(IntermediateOutputPath)zod-schemas.stamp";
    private const string ConstantsStamp = "$(IntermediateOutputPath)api-constants.stamp";
    private const string RemoteStamp = "$(IntermediateOutputPath)remote-functions.list";

    private const string Forced = "'$(_GenerateNSwagClientExplicit)' == 'true'";

    private static readonly string ProjectDirectory = Path.Combine(RepoTree.Root, "src", "API", "Nocturne.API");
    private static readonly string WebDirectory = Path.Combine(RepoTree.Root, "src", "Web");

    private static readonly XDocument Project = XDocument.Load(Path.Combine(ProjectDirectory, "Nocturne.API.csproj"));

    private static XElement Target(string name) =>
        Project.Descendants("Target").Single(target => (string?)target.Attribute("Name") == name);

    private static string[] Files(XElement element, string attribute) =>
        element.Attribute(attribute)!.Value.Split(';');

    private static string OnDisk(string value) =>
        Path.GetFullPath(value.Replace("$(MSBuildProjectDirectory)", ProjectDirectory));

    private static string PropertyPath(string name) => OnDisk(Project.Descendants(name).Single().Value);

    private static JsonElement WebPackage()
    {
        using var document = JsonDocument.Parse(File.ReadAllText(Path.Combine(WebDirectory, "package.json")));
        return document.RootElement.Clone();
    }

    private static string InvalidationOf(string stamp)
    {
        var invalidate = Target(InvalidateStep);
        invalidate.Elements("Delete").Single().Attribute("Files")!.Value.Should().Be("@(_InvalidStamp)");
        return invalidate.Descendants("_InvalidStamp")
            .Single(item => (string?)item.Attribute("Include") == stamp)
            .Attribute("Condition")!.Value;
    }

    [Theory]
    [InlineData(ClientStep, ClientStamp, "$(TargetRefPath)", "nswag.json", "$(_NSwagVersionFile)", "@(_DocumentValueFile)")]
    [InlineData(ZodStep, ZodStamp, ClientStamp, "@(_ZodGeneratorFile)")]
    [InlineData(ConstantsStep, ConstantsStamp, ClientStamp, "@(_ApiConstantsGeneratorFile)")]
    [InlineData(RemoteStep, RemoteStamp, ClientStamp, "$(_RemoteCodegenConfigFile)", "$(_RemoteCodegenVersionFile)")]
    public void AStepRerunsForWhatItReadsAndHasAStampOfItsOwn(string step, string stamp, params string[] inputs)
    {
        Files(Target(step), "Inputs").Should().BeEquivalentTo(inputs);
        Files(Target(step), "Outputs").Should().Equal(stamp);
    }

    [Theory]
    [InlineData("_ZodGeneratorFile", "generate-zod-schemas")]
    [InlineData("_ApiConstantsGeneratorFile", "generate-api-constants")]
    public void AGeneratorsInputsAreEveryFileBesideTheScriptItsStepRuns(string item, string script)
    {
        var include = Project.Descendants(item).Single().Attribute("Include")!.Value;
        include.Should().EndWith("/**/*");

        var command = WebPackage().GetProperty("scripts").GetProperty(script).GetString()!;
        var entry = Path.GetFullPath(Path.Combine(WebDirectory, command["node ".Length..]));
        File.Exists(entry).Should().BeTrue();
        OnDisk(include[..^"/**/*".Length]).Should().Be(Path.GetDirectoryName(entry));

        Project.Descendants("Exec").Should().ContainSingle(exec =>
            (string?)exec.Attribute("Command") == $"pnpm run {script}");
    }

    [Fact]
    public void TheRemoteStepReadsTheConfigAndTheFileThatPinsTheGenerator()
    {
        File.Exists(PropertyPath("_RemoteCodegenConfigFile")).Should().BeTrue();
        PropertyPath("_RemoteCodegenVersionFile").Should().Be(Path.Combine(WebDirectory, "package.json"));

        var package = WebPackage();
        package.GetProperty("scripts").GetProperty("generate-remote-functions").GetString()
            .Should().Be("openapi-remote-codegen");
        package.GetProperty("devDependencies").GetProperty("openapi-remote-codegen").GetString()
            .Should().MatchRegex(@"^\d+\.\d+\.\d+$", "a range would let the version change with no change here");
    }

    [Fact]
    public void TheClientStepReadsTheFilesWhoseValuesTheDocumentLists()
    {
        var files = Files(Project.Descendants("_DocumentValueFile").Single(), "Include");

        files.Should().Equal(
            "Configuration/CredentialPages.cs",
            "Configuration/CredentialPathRedactor.cs",
            "Authorization/AnalyticsReadScopeGuards.cs",
            "../../Core/Nocturne.Core.Models/Authorization/Scope.cs",
            "../../Core/Nocturne.Core.Models/Authorization/KnownOAuthClients.cs",
            "OpenApi/DataSourcesDocumentProcessor.cs",
            "Services/Connectors/DataSourceService.cs",
            "../../Core/Nocturne.Core.Constants/DataSourceNames.cs",
            "../../Core/Nocturne.Core.Constants/DataSources.cs",
            "../../Connectors/*/Configurations/*ConnectorConfiguration.cs",
            "$(IntermediateOutputPath)page-route-ids.txt");
        files.SkipLast(1).Where(file => !file.Contains('*')).Should().AllSatisfy(file => File.Exists(Path.Combine(ProjectDirectory, file)).Should().BeTrue());
        Project.Descendants("_PageRouteIdsFile").Single().Value.Should().Be(files[^1]);
    }

    [Fact]
    public void TheClientStepReadsEveryConnectorRegistration()
    {
        var registrations = RepoTree
            .EnumerateFiles(Path.Combine(RepoTree.Root, "src", "Connectors"), "*.cs")
            .Where(file => File.ReadLines(file).Any(line => line.StartsWith("[ConnectorRegistration(", StringComparison.Ordinal)))
            .ToList();
        registrations.Should().HaveCountGreaterThan(10).And.AllSatisfy(file =>
        {
            file.Should().EndWith("ConnectorConfiguration.cs");
            Path.GetFileName(Path.GetDirectoryName(file)).Should().Be("Configurations");
        });
    }

    [Fact]
    public void TheClientStepReadsTheFileThatPinsNSwag()
    {
        var file = PropertyPath("_NSwagVersionFile");
        file.Should().Be(Path.Combine(RepoTree.Root, "Directory.Packages.props"));

        XDocument.Load(file).Descendants("PackageVersion")
            .Single(package => (string?)package.Attribute("Include") == "NSwag.MSBuild")
            .Attribute("Version")!.Value.Should().MatchRegex(@"^\d+\.\d+\.\d+$");
        Project.Descendants("PackageReference")
            .Single(package => (string?)package.Attribute("Include") == "NSwag.MSBuild")
            .Attribute("VersionOverride").Should().BeNull("the version would then change outside the input");
    }

    [Fact]
    public void EachStampIsWrittenLastAndOnlyByItsOwnStep()
    {
        Project.Descendants("Touch").Select(touch => (touch, "Files"))
            .Concat(Project.Descendants("WriteLinesToFile").Select(write => (write, "File")))
            .Select(((XElement Task, string Attribute) write) => (
                Step: write.Task.Parent!.Attribute("Name")!.Value,
                Stamp: write.Task.Attribute(write.Attribute)!.Value))
            .Where(write => write.Stamp.StartsWith("$(IntermediateOutputPath)", StringComparison.Ordinal))
            .Should().BeEquivalentTo(new[]
            {
                (ClientStep, ClientStamp),
                (ZodStep, ZodStamp),
                (ConstantsStep, ConstantsStamp),
                (RemoteStep, RemoteStamp),
            });

        foreach (var step in new[] { ClientStep, ZodStep, ConstantsStep, RemoteStep })
        {
            Target(step).Elements().Last().Name.LocalName
                .Should().BeOneOf(["Touch", "WriteLinesToFile"], "a step that fails must not leave a stamp");
            Target(step).Elements("Exec").Single().Attribute("ContinueOnError")!.Value.Should().Be("false");
        }

        Project.Descendants("Touch").Should().AllSatisfy(touch =>
            touch.Attribute("AlwaysCreate")!.Value.Should().Be("true"));
    }

    [Fact]
    public void TheStepsRunAfterTheOnesTheyRead()
    {
        Target(InvalidateStep).Attribute("AfterTargets")!.Value.Should().Be("PostBuildEvent");
        Target(ClientStep).Attribute("AfterTargets")!.Value.Should().Be(InvalidateStep);
        Target(ZodStep).Attribute("AfterTargets")!.Value.Should().Be(ClientStep);
        Target(ConstantsStep).Attribute("AfterTargets")!.Value.Should().Be(ZodStep);
        Target(RemoteStep).Attribute("AfterTargets")!.Value.Should().Be(ConstantsStep);
    }

    [Theory]
    [InlineData(ClientStamp, "_OpenApiSpecFile", "_ApiClientPackageFile")]
    [InlineData(ZodStamp, "_ZodSchemasFile")]
    [InlineData(ConstantsStamp, "_KnownOAuthClientsFile", "_CredentialRoutesFile", "_ScopeRulesFile", "_DataSourcesFile")]
    public void AForcedRunOrAMissingOutputInvalidatesTheStampOfTheStepThatWritesIt(string stamp, params string[] outputs)
    {
        InvalidationOf(stamp).Should().Be(
            string.Join(" Or ", outputs.Select(output => $"!Exists('$({output})')").Prepend(Forced)));
    }

    [Fact]
    public void AForcedRunOrAMissingListedFileInvalidatesTheRemoteStep()
    {
        InvalidationOf(RemoteStamp).Should().Be($"{Forced} Or '@(_MissingRemoteFile)' != ''");

        var invalidate = Target(InvalidateStep);
        var read = invalidate.Elements("ReadLinesFromFile").Single();
        read.Attribute("File")!.Value.Should().Be(RemoteStamp);
        read.Element("Output")!.Attribute("ItemName")!.Value.Should().Be("_WrittenRemoteFile");

        var missing = invalidate.Descendants("_MissingRemoteFile").Single();
        missing.Attribute("Include")!.Value.Should().Be("@(_WrittenRemoteFile)");
        missing.Attribute("Condition")!.Value.Should().Be("!Exists('%(_WrittenRemoteFile.Identity)')");
    }

    [Fact]
    public void TheRemoteStepListsTheFilesItLeft()
    {
        var step = Target(RemoteStep);
        var write = step.Elements("WriteLinesToFile").Single();
        write.Attribute("Lines")!.Value.Should().Be("@(_RemoteFile)");
        write.Attribute("Overwrite")!.Value.Should().Be("true");
        write.Attribute("WriteOnlyWhenDifferent")!.Value.Should().Be("false", "the list is also the step's stamp");

        const string appApi = "$(MSBuildProjectDirectory)/../../Web/packages/app/src/lib/api";
        Files(step.Descendants("_RemoteFile").Single(), "Include")
            .Should().Equal($"{appApi}/generated/*.ts", $"{appApi}/api-client.generated.ts");
    }

    [Fact]
    public void TheOutputsLookedForAreTheOnesTheGeneratorsWrite()
    {
        using var nswag = JsonDocument.Parse(File.ReadAllText(Path.Combine(ProjectDirectory, "nswag.json")));
        string NSwagOutput(string section, string generator) => Path.GetFullPath(Path.Combine(
            ProjectDirectory,
            nswag.RootElement.GetProperty(section).GetProperty(generator).GetProperty("output").GetString()!));

        PropertyPath("_OpenApiSpecFile").Should().Be(NSwagOutput("documentGenerator", "aspNetCoreToOpenApi"));
        PropertyPath("_ApiClientPackageFile").Should().Be(NSwagOutput("codeGenerators", "openApiToTypeScriptClient"));

        ShouldBeWrittenBy("generateZodSchemas", "_ZodSchemasFile");
        ShouldBeWrittenBy("generateApiConstants", "_KnownOAuthClientsFile");
        ShouldBeWrittenBy("generateApiConstants", "_CredentialRoutesFile");
        ShouldBeWrittenBy("generateApiConstants", "_ScopeRulesFile");
        ShouldBeWrittenBy("generateApiConstants", "_DataSourcesFile");

        static void ShouldBeWrittenBy(string generator, string property)
        {
            var output = Path.GetRelativePath(WebDirectory, PropertyPath(property)).Replace('\\', '/');
            File.ReadAllText(Path.Combine(WebDirectory, "utils", generator, "index.ts"))
                .Should().Contain($"\"../../{output}\"");
        }
    }

    [Fact]
    public void AWatchRebuildOrAPublishSkipsEveryStepUnlessForced()
    {
        foreach (var step in new[] { InvalidateStep, ClientStep, ZodStep, ConstantsStep, RemoteStep })
        {
            Target(step).Attribute("Condition")!.Value.Should().Be("'$(GenerateNSwagClient)' == 'true'");
        }

        Project.Descendants("GenerateNSwagClient")
            .Select(flag => (flag.Value, Condition: flag.Attribute("Condition")!.Value))
            .Should().Equal(
                ("true", "'$(GenerateNSwagClient)' == ''"),
                ("false", "'$(_GenerateNSwagClientExplicit)' == '' And '$(DOTNET_WATCH_ITERATION)' != ''"),
                ("false", "'$(_GenerateNSwagClientExplicit)' == '' And '$(PublishDir)' != ''"));
    }
}
