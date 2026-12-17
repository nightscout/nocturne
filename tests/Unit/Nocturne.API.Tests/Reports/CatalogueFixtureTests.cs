using FluentAssertions;
using Xunit;

namespace Nocturne.API.Tests.Reports;

[Trait("Category", "Unit")]
[Trait("Category", "Guard")]
public class CatalogueFixtureTests
{
    [Fact]
    public void The_web_apps_catalogue_fixture_is_what_the_api_catalogue_generates()
    {
        var generated = CatalogueFixture.Render();

        if (Environment.GetEnvironmentVariable(CatalogueFixture.UpdateVariable) == "1")
        {
            File.WriteAllText(CatalogueFixture.Path, generated);
            return;
        }

        File.ReadAllText(CatalogueFixture.Path).ReplaceLineEndings("\n").Should().Be(
            generated,
            "the report catalogue changed: regenerate {0} in Git Bash or another POSIX shell with {1}=1 scripts/test-gate.sh dotnet tests/Unit/Nocturne.API.Tests FullyQualifiedName~CatalogueFixtureTests",
            CatalogueFixture.Path, CatalogueFixture.UpdateVariable);
    }
}
