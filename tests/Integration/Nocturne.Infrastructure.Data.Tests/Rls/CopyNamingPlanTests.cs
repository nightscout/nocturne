using System.Collections;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Contracts.Infrastructure;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data.Repositories.V4;
using Nocturne.Tests.Shared.Infrastructure;
using Npgsql;

namespace Nocturne.Infrastructure.Data.Tests.Rls;

/// <summary>
/// Naming the hidden copies of a page of boluses takes three lookups by id, however long the page is, and each reads only
/// the rows of the page's groups. Without statistics a lookup can read the tenant's rows, but never more than once.
/// Every bolus of the tenant has a copy of another source.
/// </summary>
[Trait("Category", "Integration")]
public class CopyNamingPlanTests() : MigratedDatabase("copy_naming_plan")
{
    private const int Rows = 40_000;

    [Theory]
    [InlineData(1, true)]
    [InlineData(100, true)]
    [InlineData(1000, true)]
    [InlineData(1, false)]
    [InlineData(100, false)]
    [InlineData(1000, false)]
    public async Task Naming_the_copies_of_a_page_takes_three_lookups_of_its_groups(int page, bool analysed)
    {
        var tenant = Guid.NewGuid();
        await SeedAsync(tenant, analysed);
        await using var conn = await OpenAppConnectionAsync();
        await conn.PinTenantAsync(tenant);
        var capture = new QueryPlans.LastReaderCapture();
        await using var ctx = TestContexts.ContextOver(conn, tenant, capture);
        var repository = new BolusRepository(
            new TestNocturneDbContextFactory(ctx), new Mock<IDuplicateLinker>().Object, new Mock<IAuditContext>().Object,
            NullLogger<BolusRepository>.Instance);
        List<Bolus> records = [.. await repository.GetAsync(null, null, null, null, limit: page)];
        records.Should().HaveCount(page);
        capture.Commands.Clear();

        await repository.NameCopiesAsync(records);

        records.Should().OnlyContain(r => r.HiddenCopies!.Count == 1 && r.ShownAsId == null);
        capture.Commands.Should().HaveCount(3);
        foreach (var command in capture.Commands)
        {
            command.Parameters.Cast<NpgsqlParameter>().Should().ContainSingle(p => p.Value is ICollection);
            var plan = await QueryPlans.ExplainAnalyzeAsync(conn, command);
            plan.RowsHandled().Should().BeLessThan(20 * page + 100 + (analysed ? 0 : 2 * Rows), $"{command.CommandText}; plan: {plan}");
        }
    }

    private async Task SeedAsync(Guid tenant, bool analysed)
    {
        await PlanTestSupport.ForgetStatisticsAsync(this, "linked_records");
        await PlanTestSupport.SeedAsync(
            this, tenant, "boluses",
            "(id, tenant_id, timestamp, data_source, insulin, automatic, is_duplicate)",
            "gen_random_uuid(), @tid, date_trunc('minute', now()) - make_interval(mins => g), (ARRAY['a','b'])[1 + g % 2], 2, false, g % 2 = 1",
            Rows, analysed);

        await using var conn = await OpenMigratorConnectionAsync();
        await conn.PinTenantAsync(tenant);
        await conn.ExecuteAsync(
            """
            INSERT INTO linked_records (id, tenant_id, canonical_id, record_type, record_id, source_timestamp, data_source, is_primary, sys_created_at)
            SELECT gen_random_uuid(), @tid, md5(@tid::text || ((r.n - 1) / 2)::text)::uuid, 'bolus', r.id,
                   (extract(epoch FROM r.timestamp) * 1000)::bigint, r.data_source, NOT r.is_duplicate, now()
            FROM (SELECT id, timestamp, data_source, is_duplicate, row_number() OVER (ORDER BY timestamp) AS n
                  FROM boluses WHERE tenant_id = @tid) r
            """,
            ("tid", tenant));
        if (analysed)
            await conn.ExecuteAsync("ANALYZE linked_records");
    }
}
