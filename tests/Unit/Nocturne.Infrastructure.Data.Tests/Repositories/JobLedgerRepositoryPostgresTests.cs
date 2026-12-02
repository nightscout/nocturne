using Microsoft.Extensions.Time.Testing;
using Nocturne.Core.Contracts.Jobs;
using Nocturne.Tests.Shared.Infrastructure;
using Npgsql;

namespace Nocturne.Infrastructure.Data.Tests.Repositories;

/// <summary><see cref="JobLedgerRepository.FindAsync"/> over a migrated PostgreSQL ledger.</summary>
[Trait("Category", "Integration")]
public sealed class JobLedgerRepositoryPostgresTests(JobLedgerRepositoryPostgresTests.Database database)
    : IClassFixture<JobLedgerRepositoryPostgresTests.Database>, IAsyncLifetime
{
    public sealed class Database() : MigratedDatabase("job_ledger_find");

    private static readonly DateTimeOffset Start = new(2026, 10, 1, 0, 0, 0, TimeSpan.Zero);

    private readonly FakeTimeProvider _clock = new(Start);

    public async Task InitializeAsync()
    {
        await using var conn = new NpgsqlConnection(database.MigratorConnectionString);
        await conn.OpenAsync();
        await using var reset = new NpgsqlCommand("DELETE FROM job_ledger; DELETE FROM tenants;", conn);
        await reset.ExecuteNonQueryAsync();
    }

    public Task DisposeAsync() => Task.CompletedTask;

    private IJobLedger Ledger() => new JobLedgerRepository(
        TestDbContextFactory.ForOptions(
            new DbContextOptionsBuilder<NocturneDbContext>().UseNpgsql(database.AppConnectionString).Options),
        _clock);

    private async Task<Guid> SeedTenantAsync()
    {
        var tenant = Guid.CreateVersion7();
        await using var conn = new NpgsqlConnection(database.MigratorConnectionString);
        await conn.OpenAsync();
        await conn.SeedTenantAsync(tenant, tenant.ToString("N"), "T");
        return tenant;
    }

    [Fact]
    public async Task Finds_the_row_of_one_job_and_tenant_and_nothing_for_another()
    {
        var tenant = await SeedTenantAsync();
        var other = await SeedTenantAsync();
        var ledger = Ledger();
        await ledger.RequestAsync("seed", tenant, default);
        await ledger.RequestAsync("seed", other, default);
        await ledger.RequestAsync("sweep", tenant, default);

        var row = await ledger.FindAsync("seed", tenant, default);

        row.Should().NotBeNull();
        row!.Job.Should().Be("seed");
        row.TenantId.Should().Be(tenant);
        row.NextDueAt.Should().Be(Start, "a request makes the row due now");
        row.Attempts.Should().Be(0);
        (await ledger.FindAsync("refold", tenant, default)).Should().BeNull("the tenant has no row of that job");
        (await ledger.FindAsync("seed", null, default)).Should().BeNull("the job has no platform row");
    }

    [Fact]
    public async Task A_listing_holds_its_limit_and_says_when_more_rows_are_stored()
    {
        var tenant = await SeedTenantAsync();
        var ledger = Ledger();
        foreach (var job in new[] { "a", "b", "c" })
            await ledger.RequestAsync(job, tenant, default);

        var capped = await ledger.ListAsync(2, default);
        capped.Rows.Select(r => r.Job).Should().Equal("a", "b");
        capped.Capped.Should().BeTrue();

        var whole = await ledger.ListAsync(3, default);
        whole.Rows.Should().HaveCount(3);
        whole.Capped.Should().BeFalse();
    }
}
