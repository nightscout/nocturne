namespace Nocturne.Infrastructure.Data.Tests;

/// <summary>
/// A permanent delete in each of the five Nightscout v3 collections of records leaves a re-creation
/// block, so a re-upload of an erased document is held back as a user-deleted one is (owner decision on
/// #1827). An erased setting leaves none (<see cref="V3CollectionTables.Collections"/>).
/// </summary>
[Trait("Category", "Unit")]
public class V3CollectionTablesTests
{
    [Fact]
    public void EveryCollection_IsDescribed() =>
        V3CollectionTables.Collections.Keys.Should().BeEquivalentTo(Enum.GetValues<V3Collection>());

    [Theory]
    [InlineData(V3Collection.Entries)]
    [InlineData(V3Collection.Treatments)]
    [InlineData(V3Collection.DeviceStatus)]
    [InlineData(V3Collection.Food)]
    [InlineData(V3Collection.Profile)]
    public void AnErasure_LeavesABlock(V3Collection collection) =>
        V3CollectionTables.Collections[collection].ErasureLeavesBlock.Should().BeTrue();

    [Fact]
    public void ASettingsErasure_LeavesNoBlock() =>
        V3CollectionTables.Collections[V3Collection.Settings].ErasureLeavesBlock.Should().BeFalse();

    /// <summary>
    /// A part with no correlation id would never be found, and one the purge skips would be kept for ever.
    /// </summary>
    [Fact]
    public void EveryPurgeablePart_IsCorrelatedAndOutsideTheKeptTables()
    {
        using var context = new NocturneDbContext(
            new DbContextOptionsBuilder<NocturneDbContext>().UseSqlite("DataSource=:memory:").Options);
        var kept = V3CollectionTables.TableNames(context.Model);

        var parts = V3CollectionTables.Collections.Values.SelectMany(c => c.PurgeableParts)
            .Select(type => context.Model.FindEntityType(type)!)
            .ToList();

        parts.Should().NotBeEmpty();
        parts.Should().OnlyContain(part => part.FindProperty("CorrelationId") != null && !kept.Contains(part.GetTableName()!));
    }
}
