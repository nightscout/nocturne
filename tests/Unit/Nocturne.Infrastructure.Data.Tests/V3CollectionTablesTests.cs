namespace Nocturne.Infrastructure.Data.Tests;

/// <summary>
/// A permanent delete in each of the five Nightscout v3 collections of records leaves a re-creation
/// block, so a re-upload of an erased document is held back as a user-deleted one is (owner decision on
/// #1827). An erased setting leaves none, so AAPS can write a pairing secret's identifier again (owner
/// decision on #4941).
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
}
