namespace Nocturne.Infrastructure.Data.Tests;

/// <summary>
/// A bulk soft delete stamps the caller's selected ids with every keyed query filter but the tenant's
/// lifted, as <c>AuditedBulkDeleteExtensions.SoftDeleteRowsAsync</c> lifts them by name. A filter the
/// model gains has to be named there too, or a row the caller selected is counted and not deleted.
/// </summary>
public class SoftDeleteLiftedFilterKeysTests
{
    private static readonly string[] LiftedByTheStamp =
        [NocturneDbContext.SoftDeleteFilterKey, NocturneDbContext.InferredSensorSessionFilterKey];

    [Fact]
    public void The_stamp_lifts_every_keyed_filter_the_model_declares_but_the_tenants()
    {
        using var context = OfflineDbContext.Create();

        var declared = context.Model.GetEntityTypes()
            .SelectMany(entity => entity.GetDeclaredQueryFilters())
            .Select(filter => filter.Key)
            .OfType<string>()
            .Where(key => key != NocturneDbContext.TenantFilterKey)
            .Distinct();

        declared.Should().BeEquivalentTo(LiftedByTheStamp);
    }
}
