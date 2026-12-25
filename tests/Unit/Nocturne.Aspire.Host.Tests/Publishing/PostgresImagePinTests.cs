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
        Path.Combine("deploy", "docker-compose", "docker-compose.yaml"),
        Path.Combine("deploy", "portainer", "docker-compose.yaml"),
        Path.Combine("deploy", "helm", "nocturne", "values.yaml"),
        Path.Combine("e2e", "docker-compose.yml"),
        Path.Combine("scripts", "test-gate.sh"),
        Path.Combine("scripts", "squash-migrations.cs"),
        Path.Combine("tests", "README.md"),
        Path.Combine("tests", "Shared", "Nocturne.Tests.Shared", "Infrastructure", "SharedPostgres.cs"),
        Path.Combine("tests", "Performance", "Nocturne.Infrastructure.Data.Performance.Tests", "Infrastructure", "PostgresFixture.cs"),
        Path.Combine("src", "Web", "packages", "portal", "src", "routes", "docs", "installation", "docker-compose", "+page.svelte"),
        Path.Combine("src", "Web", "packages", "portal", "src", "routes", "docs", "installation", "move-server", "+page.svelte"));

    // A host named postgres in a connection string or a service key is not an image. Whatever follows
    // the colon up to a blank, a quote or a backtick is the tag, so a variable or a digest is read whole.
    // Helm values name the repository and the tag on lines of their own.
    [GeneratedRegex(@"(?:(?<![\w@-])postgres:|repository: postgres\s+tag: ""?)(?<tag>[^\s""'`]+)", RegexOptions.CultureInvariant)]
    private static partial Regex PostgresImage();

    private static bool IsPublished(string tag)
        => tag == PublishedStack.PostgresImageTag || tag == $"{PublishedStack.PostgresImageTag}-alpine";

    [Theory]
    [MemberData(nameof(PinnedFiles))]
    public void TheFileRunsThePublishedPostgresRelease(string file)
    {
        var tags = PostgresImage().Matches(File.ReadAllText(Path.Combine(RepoTree.Root, file)))
            .Select(match => match.Groups["tag"].Value)
            .ToList();

        tags.Should().NotBeEmpty($"{file} starts a postgres image; drop it from this list if it no longer does");
        tags.Where(tag => !IsPublished(tag)).Should().BeEmpty(
            $"{file} has to run the postgres release PublishedStack.PostgresImageTag names, alpine or not");
    }

    [Theory]
    [InlineData("image: postgres:17.12-alpine", "17.12-alpine")]
    [InlineData("\"docker.io/library/postgres:17.12\"", "17.12")]
    [InlineData("PG_IMAGE=postgres:17", "17")]
    [InlineData("new PostgreSqlBuilder(\"postgres:16.4\")", "16.4")]
    [InlineData("| `postgres:17.12-alpine` |", "17.12-alpine")]
    [InlineData("image: postgres:latest", "latest")]
    [InlineData("image: postgres:${PG_TAG:-17.6}", "${PG_TAG:-17.6}")]
    [InlineData("image: postgres:17.12@sha256:0123abcd", "17.12@sha256:0123abcd")]
    [InlineData("    repository: postgres\n    tag: \"17-alpine\"", "17-alpine")]
    [InlineData("    repository: postgres\r\n    tag: 17.12", "17.12")]
    public void AnImageReferenceIsReadWhole(string line, string tag)
        => PostgresImage().Match(line).Groups["tag"].Value.Should().Be(tag);

    [Theory]
    [InlineData("17.12", true)]
    [InlineData("17.12-alpine", true)]
    [InlineData("17", false)]
    [InlineData("17.6", false)]
    [InlineData("latest", false)]
    [InlineData("alpine", false)]
    [InlineData("${PG_TAG:-17.6}", false)]
    [InlineData("17.12@sha256:0123abcd", false)]
    [InlineData("17.12-bookworm", false)]
    public void OnlyThePublishedReleaseIsAccepted(string tag, bool published)
        => IsPublished(tag).Should().Be(published);

    [Theory]
    [InlineData("postgresql://web:secret@postgres:5432/nocturne")]
    [InlineData("  postgres:")]
    [InlineData("  postgres: {}")]
    [InlineData("  nocturne-postgres:")]
    [InlineData("pg_dump 17.6 and later")]
    public void AnythingElseIsNot(string line)
        => PostgresImage().IsMatch(line).Should().BeFalse();
}
