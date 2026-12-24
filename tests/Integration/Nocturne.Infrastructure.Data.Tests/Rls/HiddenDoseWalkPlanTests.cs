using Nocturne.Infrastructure.Data.Services.Deduplication;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.Infrastructure.Data.Tests.Rls;

/// <summary>
/// A page of the walk of <see cref="HiddenDoseSplit"/> reads its links from the index of a tenant's
/// non-primary links, in the index's order, and no link of another tenant.
/// </summary>
[Trait("Category", "Integration")]
[Collection("RLS completeness")]
public class HiddenDoseWalkPlanTests(RlsCompletenessFixture fx)
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_page_reads_the_index_of_the_tenants_copies(bool resumed)
    {
        var tenant = Guid.NewGuid();
        await PlanTestSupport.SeedAsync(
            fx, tenant, "linked_records",
            "(id, tenant_id, canonical_id, record_type, record_id, source_timestamp, data_source, is_primary, sys_created_at)",
            "gen_random_uuid(), @tid, gen_random_uuid(), 'bolus', gen_random_uuid(), g, 'trio', g % 2 = 0, now()",
            20_000);

        await using var conn = await fx.OpenAppConnectionAsync();
        await conn.PinTenantAsync(tenant);
        var capture = new QueryPlans.LastReaderCapture();
        await using var ctx = TestContexts.ContextOver(conn, tenant, capture);
        (await HiddenDoseSplit.NextPageAsync(ctx, RecordType.Bolus, resumed ? Guid.Empty : null, default))
            .Should().HaveCount(HiddenDoseSplit.PageSize);

        var plan = await QueryPlans.ExplainAsync(conn, capture.Command!);
        plan.Descendants("Index Name").Should().Equal(["ix_linked_records_tenant_type_not_primary"], plan.ToString());
        plan.Descendants("Node Type").Should().NotContain("Sort", plan.ToString());
    }
}
