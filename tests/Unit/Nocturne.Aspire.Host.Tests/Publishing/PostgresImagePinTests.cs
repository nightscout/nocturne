using System.Text.RegularExpressions;
using FluentAssertions;
using Nocturne.Aspire.Host.Publishing;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;

namespace Nocturne.Aspire.Host.Tests.Publishing;

/// <summary>
/// The files that start a postgres image outside the AppHost run the release
/// <see cref="PublishedStack.PostgresImageTag"/> names, so a self-hosted stack, the tests and the
/// docs never run a different one.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Category", "Guard")]
public partial class PostgresImagePinTests
{
    public static TheoryData<string> PinnedFiles => new(
        "aspire-manifest.json",
        Path.Combine("deploy", "docker-compose", "docker-compose.yaml"),
        Path.Combine("deploy", "portainer", "docker-compose.yaml"),
        Path.Combine("e2e", "docker-compose.yml"),
        Path.Combine("scripts", "test-gate.sh"),
        Path.Combine("scripts", "squash-migrations.cs"),
        Path.Combine("tests", "README.md"),
        Path.Combine("tests", "Shared", "Nocturne.Tests.Shared", "Infrastructure", "SharedPostgres.cs"),
        Path.Combine("tests", "Performance", "Nocturne.Infrastructure.Data.Performance.Tests", "Infrastructure", "PostgresFixture.cs"),
        Path.Combine("src", "Web", "packages", "portal", "src", "routes", "docs", "installation", "docker-compose", "+page.svelte"),
        Path.Combine("src", "Web", "packages", "portal", "src", "routes", "docs", "installation", "move-server", "+page.svelte"));

    // A host named postgres in a connection string or a service key is not an image.
    [GeneratedRegex(@"(?<![\w@-])postgres:(?<release>\d[\w.]*)(?<variant>-[\w.-]+)?", RegexOptions.CultureInvariant)]
    private static partial Regex PostgresImage();

    [Theory]
    [MemberData(nameof(PinnedFiles))]
    public void TheFileRunsThePublishedPostgresRelease(string file)
    {
        var releases = PostgresImage().Matches(File.ReadAllText(Path.Combine(RepoTree.Root, file)))
            .Select(match => match.Groups["release"].Value)
            .ToList();

        releases.Should().NotBeEmpty($"{file} starts a postgres image; drop it from this list if it no longer does");
        releases.Should().AllBe(PublishedStack.PostgresImageTag,
            $"{file} has to run the postgres release PublishedStack.PostgresImageTag names");
    }

    [Theory]
    [InlineData("image: postgres:17.12-alpine", "17.12")]
    [InlineData("\"docker.io/library/postgres:17.12\"", "17.12")]
    [InlineData("PG_IMAGE=postgres:17", "17")]
    [InlineData("new PostgreSqlBuilder(\"postgres:16.4\")", "16.4")]
    public void AnImageReferenceIsRead(string line, string release)
        => PostgresImage().Match(line).Groups["release"].Value.Should().Be(release);

    [Theory]
    [InlineData("postgresql://web:secret@postgres:5432/nocturne")]
    [InlineData("  postgres:")]
    [InlineData("  nocturne-postgres:")]
    [InlineData("pg_dump 17.6 and later")]
    public void AnythingElseIsNot(string line)
        => PostgresImage().IsMatch(line).Should().BeFalse();
}
