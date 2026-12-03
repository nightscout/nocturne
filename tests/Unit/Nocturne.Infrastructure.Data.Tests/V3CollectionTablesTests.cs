namespace Nocturne.Infrastructure.Data.Tests;

/// <summary>
/// A permanent delete in each of the five Nightscout v3 collections leaves a re-creation block, so a
/// re-upload of an erased document is held back as a user-deleted one is (owner decision on #1827).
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
}
