using System.Text.RegularExpressions;
using FluentAssertions;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;

namespace Nocturne.Connectors.Core.Tests.Services;

/// <summary>
/// A connector leaves a record's id to the publish, which stamps one only where none is set, takes the
/// correlation id of a group from <c>ConnectorLegacyIds.GroupOf</c>, which gives the same one at every sync, and
/// builds its stored keys through <c>ConnectorLegacyIds</c>, so the prefix comes from its registration
/// rather than a literal spelled again at each site.
/// </summary>
/// <remarks>
/// A source scan over every file of every connector project but Core. It cannot see an id minted
/// another way (<c>Guid.NewGuid</c>, a helper in another assembly), a prefix held in a constant or
/// assembled by concatenation (<c>"glooko" + "_"</c>), a key that carries no prefix at all, or a
/// suffix appended to a key already built.
/// </remarks>
[Trait("Category", "Guard")]
public partial class ConnectorRecordIdentityRuleTests
{
    [GeneratedRegex(@"\bGuid\.CreateVersion7\s*\(")]
    private static partial Regex MintsAnId();

    [GeneratedRegex(@"\bLegacyIdPrefix\s*=\s*""(?<prefix>[^""]+)""")]
    private static partial Regex DeclaresAPrefix();

    [Fact]
    public void NoConnectorMintsAnIdOrSpellsAKeyPrefix()
    {
        var prefixes = DeclaredPrefixes();

        var offences = SourcesOutsideCore()
            .SelectMany(file => OffencesIn(Relative(file), File.ReadAllText(file), prefixes))
            .ToList();

        offences.Should().BeEmpty(
            "the publish stamps a record's id, and ConnectorLegacyIds builds its key from the registered prefix");
    }

    [Fact]
    public void TheScanFlagsAMintedIdAndAHandBuiltPrefix()
    {
        const string source = """
            var a = new Bolus { Id = Guid.CreateVersion7(), LegacyId = $"tandem_bolus_{id}" };
            var b = "glooko_" + key;
            var c = LegacyIds.Of("bolus", id);
            var d = "tandemish";
            """;

        OffencesIn("X.cs", source, ["tandem", "glooko"]).Select(o => o.Reason).Should().Equal(
            "mints an id: Guid.CreateVersion7(",
            "spells a key prefix: \"tandem_",
            "spells a key prefix: \"glooko_");
    }

    [Fact]
    public void TheScanSeesTheConnectorPrefixes()
    {
        DeclaredPrefixes().Should().Contain(["carelink", "dexcom", "glooko", "mylife", "tandem", "tidepool", "twiist"]);
    }

    private static IEnumerable<(string File, string Reason)> OffencesIn(
        string file, string text, IReadOnlyCollection<string> prefixes)
    {
        foreach (Match _ in MintsAnId().Matches(text))
            yield return (file, "mints an id: Guid.CreateVersion7(");

        var literal = new Regex($@"""(?<prefix>{string.Join('|', prefixes.Select(Regex.Escape))})_");
        foreach (Match match in literal.Matches(text))
            yield return (file, $"spells a key prefix: \"{match.Groups["prefix"].Value}_");
    }

    private static List<string> DeclaredPrefixes() =>
        [.. SourcesOutsideCore().SelectMany(file => DeclaresAPrefix().Matches(File.ReadAllText(file)))
            .Select(match => match.Groups["prefix"].Value)
            .Distinct()];

    private static string Connectors() => Path.Combine(RepoTree.Root, "src", "Connectors");

    private static string Relative(string file) =>
        Path.GetRelativePath(Connectors(), file).Replace(Path.DirectorySeparatorChar, '/');

    private static List<string> SourcesOutsideCore() =>
        [.. RepositoryTree.ConnectorSources()
            .Where(file => !Relative(file).StartsWith("Nocturne.Connectors.Core/", StringComparison.Ordinal))];
}
