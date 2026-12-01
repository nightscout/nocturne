using Nocturne.Core.Contracts.Audit;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Tests.Shared.Infrastructure;
using Npgsql;

namespace Nocturne.Infrastructure.Data.Tests.Extensions;

/// <summary>
/// A bulk soft delete whose commit landed but reported failure reports what it deleted and is not run
/// again, even when a restore landed between the commit and the check. On PostgreSQL, where the
/// commit is judged by its transaction.
/// </summary>
[Trait("Category", "Integration")]
public class AuditedSoftDeleteLostCommitPostgresTests(AuditedSoftDeleteLostCommitPostgresTests.Database database)
    : IClassFixture<AuditedSoftDeleteLostCommitPostgresTests.Database>
{
    private static readonly DateTime T0 = new(2026, 3, 1, 8, 0, 0, DateTimeKind.Utc);

    public sealed class Database() : MigratedDatabase("audited_soft_delete_lost_commit");

    private NocturneDbContext Context(Guid tenant) => TestContexts.Context(database.AppConnectionString, tenant);

    private async Task<(Guid Tenant, List<Guid> Ids)> SeedBolusesAsync()
    {
        var tenant = Guid.NewGuid();
        await using (var conn = new NpgsqlConnection(database.MigratorConnectionString))
        {
            await conn.OpenAsync();
            await conn.SeedTenantAsync(tenant, $"soft-delete-{tenant:N}", "audited-soft-delete-test");
        }

        var rows = Enumerable.Range(0, 2).Select(i => new BolusEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenant,
            Timestamp = T0.AddMinutes(i),
            DataSource = "synthetic",
            Insulin = 1.0,
        }).ToList();
        await using var seed = Context(tenant);
        seed.Boluses.AddRange(rows);
        await seed.SaveChangesAsync();
        return (tenant, rows.Select(r => r.Id).ToList());
    }

    private NocturneDbContext LosingItsCommit(
        Guid tenant, List<Guid> ids, out FirstTransactionFault fault, TransactionFault at = TransactionFault.AfterCommit)
    {
        fault = new FirstTransactionFault(at, async () =>
        {
            await using var writer = Context(tenant);
            await writer.Boluses.IgnoreQueryFilters().Where(b => ids.Contains(b.Id))
                .ExecuteUpdateAsync(s => s.SetProperty(b => b.DeletedAt, (DateTime?)null));
        });
        return TestContexts.Context(
            database.AppConnectionString, tenant, [fault], o => o.ExecutionStrategy(d => new RetryOnTransientFault(d)));
    }

    private async Task<int> DeletedAsync(Guid tenant)
    {
        await using var db = Context(tenant);
        return await db.Boluses.IgnoreQueryFilters().CountAsync(b => b.DeletedAt != null);
    }

    [Fact]
    public async Task A_soft_delete_reports_its_rows_though_they_were_restored_after_the_commit()
    {
        var (tenant, ids) = await SeedBolusesAsync();
        await using var retrying = LosingItsCommit(tenant, ids, out var fault);

        var count = await retrying.AuditedSoftDeleteAsync(
            retrying.Boluses, new Mock<IAuditContext>().Object, "data_source=synthetic");

        fault.Fired.Should().BeTrue();
        count.Should().Be(2);
        (await DeletedAsync(tenant)).Should().Be(0, "the restore is not deleted again by a replay");
    }

    [Fact]
    public async Task A_soft_delete_with_entities_reports_its_rows_though_they_were_restored_after_the_commit()
    {
        var (tenant, ids) = await SeedBolusesAsync();
        await using var retrying = LosingItsCommit(tenant, ids, out var fault);

        var result = await retrying.AuditedSoftDeleteWithEntitiesAsync(
            retrying.Boluses, new Mock<IAuditContext>().Object, "data_source=synthetic");

        fault.Fired.Should().BeTrue();
        result.Count.Should().Be(2);
        result.Entities.Select(e => e.Id).Should().BeEquivalentTo(ids);
        (await DeletedAsync(tenant)).Should().Be(0, "the restore is not deleted again by a replay");
    }

    [Fact]
    public async Task A_soft_delete_whose_commit_was_rolled_back_is_made_by_its_replay()
    {
        var (tenant, ids) = await SeedBolusesAsync();
        await using var retrying = LosingItsCommit(tenant, ids, out var fault, TransactionFault.BeforeCommit);

        var count = await retrying.AuditedSoftDeleteAsync(
            retrying.Boluses, new Mock<IAuditContext>().Object, "data_source=synthetic");

        fault.Fired.Should().BeTrue();
        count.Should().Be(2);
        (await DeletedAsync(tenant)).Should().Be(2);
    }

    [Fact]
    public async Task A_soft_delete_with_entities_whose_commit_was_rolled_back_is_made_by_its_replay()
    {
        var (tenant, ids) = await SeedBolusesAsync();
        await using var retrying = LosingItsCommit(tenant, ids, out var fault, TransactionFault.BeforeCommit);

        var result = await retrying.AuditedSoftDeleteWithEntitiesAsync(
            retrying.Boluses, new Mock<IAuditContext>().Object, "data_source=synthetic");

        fault.Fired.Should().BeTrue();
        result.Count.Should().Be(2);
        (await DeletedAsync(tenant)).Should().Be(2);
    }
}
