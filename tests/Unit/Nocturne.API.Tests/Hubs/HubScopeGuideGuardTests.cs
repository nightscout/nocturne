using System.Reflection;
using System.Text.RegularExpressions;
using Nocturne.API.Hubs;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.API.Tests.Hubs;

/// <summary>
/// The realtime guide's hubs table is the only place a client author learns which scopes to request, so
/// each scope a mapped hub's <see cref="HubScopeAttribute"/> names must be in that hub's scope cell.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Category", "Guard")]
public sealed partial class HubScopeGuideGuardTests
{
    private static readonly string Guide = Path.Combine(
        RepoTree.Root, "docs", "api-descriptions", "nocturne", "guides", "guide-realtime.md");

    private static readonly string Program = Path.Combine(RepoTree.Root, "src", "API", "Nocturne.API", "Program.cs");

    [GeneratedRegex(@"MapHub<(?<hub>\w+)>\(\s*""(?<path>[^""]+)""")]
    private static partial Regex MapHubCall();

    private static IReadOnlyList<(string Path, string Name)> MappedNames() =>
        [.. MapHubCall().Matches(File.ReadAllText(Program)).Select(m => (m.Groups["path"].Value, m.Groups["hub"].Value))];

    private static IReadOnlyList<(string Path, Type Hub)> MappedHubs() =>
        [.. MappedNames().Select(m => (m.Path, HubReflection.Hubs().Single(t => t.Name == m.Name)))];

    private static IReadOnlyDictionary<string, string> ScopeCellsByPath() =>
        File.ReadAllLines(Guide)
            .Select(line => line.Split('|').Select(cell => cell.Trim()).ToArray())
            .Where(cells => cells.Length >= 6 && cells[2].StartsWith("`/hubs/", StringComparison.Ordinal))
            .ToDictionary(cells => cells[2].Trim('`'), cells => cells[^2]);

    private static IReadOnlyList<string> ScopesOf(Type hub) =>
        [.. HubReflection.Methods()
            .Where(method => method.DeclaringType == hub)
            .Select(method => method.GetCustomAttribute<HubScopeAttribute>())
            .OfType<HubScopeAttribute>()
            .SelectMany(attribute => attribute.Scopes)
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)];

    [Fact]
    public void EveryMappedHubHasARowInTheGuide()
    {
        var cells = ScopeCellsByPath();

        MappedHubs().Select(hub => hub.Path).Where(path => !cells.ContainsKey(path))
            .Should().BeEmpty("each mapped hub has a row in the hubs table of the realtime guide");
    }

    [Fact]
    public void EveryScopeAMappedHubRequiresIsInItsRowOfTheGuide()
    {
        var cells = ScopeCellsByPath();

        var missing = (
            from hub in MappedHubs()
            where cells.ContainsKey(hub.Path)
            from scope in ScopesOf(hub.Hub)
            where !cells[hub.Path].Contains($"`{scope}`", StringComparison.Ordinal)
            select $"{hub.Hub.Name} ({hub.Path}) needs `{scope}`, which its row in guide-realtime.md does not name").ToList();

        missing.Should().BeEmpty();
    }

    [Fact]
    public void TheMappedHubsAreTheHubsOfTheAssembly()
    {
        var mapped = MappedNames().Select(hub => hub.Name).Order(StringComparer.Ordinal).ToList();
        var defined = HubReflection.Hubs().Select(hub => hub.Name).Order(StringComparer.Ordinal).ToList();

        mapped.Except(defined).Should().BeEmpty("Program.cs maps only hubs the API defines");
        defined.Except(mapped).Should().BeEmpty(
            "every hub the API defines is mapped in Program.cs, and the guard reads that mapping");
        mapped.Should().OnlyHaveUniqueItems();
    }
}
