using System.Xml.Linq;

namespace Nocturne.API.Tests.Infrastructure;

/// <summary>
/// Every project under <c>tests</c> that references the test SDK sets <c>IsTestProject</c> to true
/// itself. The SDK's props set it in a local build, but CI's unit job runs <c>dotnet test --no-build</c>
/// on a solution of prebuilt test assemblies and skipped a project that did not state it, so its tests
/// never ran.
/// </summary>
[Trait("Category", "Unit")]
public class TestProjectDeclarationGuardTests
{
    private const string TestSdk = "Microsoft.NET.Test.Sdk";

    [Fact]
    public void EveryProjectReferencingTheTestSdkDeclaresItIsATestProject()
    {
        var undeclared = ProjectsUnderTests()
            .Where(path => ReferencesTestSdk(XDocument.Load(path)) && !DeclaresTestProject(XDocument.Load(path)))
            .Select(path => Path.GetRelativePath(RepoSources.Root, path).Replace('\\', '/'))
            .ToList();

        undeclared.Should().BeEmpty("a test project without <IsTestProject>true</IsTestProject> is skipped by CI's unit job");
    }

    [Fact]
    public void TheGuardSeesTheTestProjectsItJudges()
    {
        ProjectsUnderTests()
            .Count(path => ReferencesTestSdk(XDocument.Load(path)))
            .Should().BeGreaterThan(10);
    }

    [Theory]
    [InlineData("<Project><ItemGroup><PackageReference Include=\"Microsoft.NET.Test.Sdk\"/></ItemGroup></Project>", true, false)]
    [InlineData("<Project><PropertyGroup><IsTestProject>true</IsTestProject></PropertyGroup><ItemGroup><PackageReference Include=\"Microsoft.NET.Test.Sdk\"/></ItemGroup></Project>", true, true)]
    [InlineData("<Project><PropertyGroup><IsTestProject>false</IsTestProject></PropertyGroup><ItemGroup><PackageReference Include=\"Microsoft.NET.Test.Sdk\"/></ItemGroup></Project>", true, false)]
    [InlineData("<Project><ItemGroup><PackageReference Include=\"FluentAssertions\"/></ItemGroup></Project>", false, false)]
    public void ReadsTheReferencesAndTheDeclarationOfAProject(string project, bool references, bool declares)
    {
        var document = XDocument.Parse(project);

        ReferencesTestSdk(document).Should().Be(references);
        DeclaresTestProject(document).Should().Be(declares);
    }

    private static IEnumerable<string> ProjectsUnderTests() =>
        Directory.EnumerateFiles(Path.Combine(RepoSources.Root, "tests"), "*.csproj", SearchOption.AllDirectories)
            .Where(path => !path.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal));

    private static bool ReferencesTestSdk(XDocument project) =>
        project.Descendants("PackageReference")
            .Any(reference => string.Equals((string?)reference.Attribute("Include"), TestSdk, StringComparison.OrdinalIgnoreCase));

    private static bool DeclaresTestProject(XDocument project) =>
        project.Descendants("IsTestProject")
            .Any(property => string.Equals(property.Value.Trim(), "true", StringComparison.OrdinalIgnoreCase));
}
