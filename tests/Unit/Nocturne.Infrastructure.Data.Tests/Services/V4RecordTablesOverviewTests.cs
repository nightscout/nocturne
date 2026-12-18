namespace Nocturne.Infrastructure.Data.Tests.Services;

[Trait("Category", "Unit")]
public class V4RecordTablesOverviewTests
{
    [Fact]
    public void ATableTheOverviewDoesNotAttribute_ListsNoSources()
    {
        using var context = OfflineDbContext.Create();

        foreach (var entity in V4RecordTables.UnattributedInOverview.Keys)
        {
            var table = V4RecordTables.Overview.Single(t => t.Table.Entity == entity);

            table.ToOverview(attributed: false).Sources(context).Should().BeNull(entity.Name);
            table.ToOverview(attributed: true).Sources(context).Should().NotBeNull(entity.Name);
        }
    }
}
