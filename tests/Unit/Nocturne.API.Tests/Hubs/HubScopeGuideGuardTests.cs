using System.Reflection;
using System.Text.RegularExpressions;
using FluentAssertions;
using Nocturne.API.Hubs;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;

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

    [GeneratedRegex(@"MapHub<(?<hub>\w+)>\(""(?<path>[^""]+)""\)")]
    private static partial Regex MapHubCall();

    private static IReadOnlyList<(string Path, Type Hub)> MappedHubs() =>
        [.. MapHubCall().Matches(File.ReadAllText(Program)).Select(m => (
            m.Groups["path"].Value,
            typeof(DataHub).Assembly.GetTypes().Single(t => t.Name == m.Groups["hub"].Value)))];

    private static IReadOnlyDictionary<string, string> ScopeCellsByPath() =>
        File.ReadAllLines(Guide)
            .Select(line => line.Split('|').Select(cell => cell.Trim()).ToArray())
            .Where(cells => cells.Length >= 6 && cells[2].StartsWith("`/hubs/", StringComparison.Ordinal))
            .ToDictionary(cells => cells[2].Trim('`'), cells => cells[^2]);

    private static IReadOnlyList<string> ScopesOf(Type hub) =>
        [.. hub.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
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
    public void TheGuardFindsTheHubsAndTheirScopes()
    {
        var hubs = MappedHubs();

        hubs.Select(hub => hub.Hub).Should().Contain([typeof(AlarmHub), typeof(HomeAssistantHub), typeof(ConfigHub)]);
        ScopesOf(typeof(AlarmHub)).Should().Contain(Nocturne.Core.Models.Authorization.Scope.AlertsAcknowledge);
    }
}
