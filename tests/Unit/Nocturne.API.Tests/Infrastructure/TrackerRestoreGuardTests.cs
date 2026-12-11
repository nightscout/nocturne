using Nocturne.Core.Models;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.API.Tests.Infrastructure;

[Trait("Category", "Unit")]
[Trait("Category", "Guard")]
public class TrackerRestoreGuardTests
{
    private const string Mapper = "src/Infrastructure/Nocturne.Infrastructure.Data/Mappers/TrackerMapper.cs";
    private const string Declaration = "src/Core/Nocturne.Core.Models/Trackers/TrackerDefinition.cs";

    /// <summary>
    /// Stored rows are restored unchecked, so only the mapper may restore one: any other caller
    /// could build a definition that breaks the rules <see cref="TrackerDefinition.Create"/> holds.
    /// </summary>
    [Fact]
    public void OnlyTheMapperRestoresATrackerDefinition()
    {
        var callers = RepoSources.Src
            .Where(file => file.Path != Mapper && file.Path != Declaration)
            .Where(file => file.Text.Contains("TrackerDefinition.Restore(", StringComparison.Ordinal))
            .Select(file => file.Path)
            .ToList();

        callers.Should().BeEmpty("a stored definition is restored unchecked, and only the mapper may do it");
    }

    [Fact]
    public void TheMapperStillRestoresDefinitions()
    {
        File.ReadAllText(Path.Combine(RepoTree.Root, Mapper)).Should().Contain("TrackerDefinition.Restore(");
    }
}
