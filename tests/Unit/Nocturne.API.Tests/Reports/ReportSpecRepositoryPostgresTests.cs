using Microsoft.EntityFrameworkCore;
using Nocturne.Core.Models.Reports;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Tests.Shared.Infrastructure;
using Npgsql;

namespace Nocturne.API.Tests.Reports;

/// <summary>
/// A custom report update that sends the <c>updatedAt</c> it read, on PostgreSQL under the runtime role: it writes only
/// while the stored value is that one, and of two writes that read the same value one wins.
/// </summary>
[Trait("Category", "Integration")]
public class ReportSpecRepositoryPostgresTests(ReportSpecRepositoryPostgresTests.Database database)
    : IClassFixture<ReportSpecRepositoryPostgresTests.Database>
{
    public sealed class Database() : MigratedDatabase("report_spec_concurrency")
    {
        // Retrying, as the API's contexts are: that strategy refuses a transaction begun outside it.
        public DbContextOptions<NocturneDbContext> Options =>
            TestContexts.Options(AppConnectionString, npgsql: TestContexts.Retrying);

        public async Task<Guid> SeedTenantAsync()
        {
            var tenant = Guid.NewGuid();
            await using var conn = new NpgsqlConnection(MigratorConnectionString);
            await conn.OpenAsync();
            await conn.SeedTenantAsync(tenant, $"report-spec-{tenant:N}", "report-spec-test");
            return tenant;
        }

        public ReportSpecRepository Repository(Guid tenant) =>
            new(new NocturneDbContext(Options) { TenantId = tenant }.AsFactory());

        public ReportSpecRepository RepositoryLosingItsCommit(Guid tenant, FirstTransactionFault fault) =>
            new(new NocturneDbContext(TestContexts.Options(
                AppConnectionString, [fault], o => o.ExecutionStrategy(d => new RetryOnTransientFault(d))))
            { TenantId = tenant }.AsFactory());

        public async Task<ReportSpecRepository> TenantAsync() => Repository(await SeedTenantAsync());
    }

    private const string Spec = """{"version":1,"panels":[]}""";

    [Fact]
    public async Task The_updated_at_a_save_returns_is_the_one_a_later_update_may_send()
    {
        var repository = await database.TenantAsync();
        var created = (await repository.CreateAsync("Mine", Spec, 1, null)).Report!;

        var renamed = await repository.UpdateAsync(created.Id, "Renamed", null, null, created.UpdatedAt);
        var again = await repository.UpdateAsync(created.Id, "Again", null, null, renamed.Report!.UpdatedAt);

        renamed.Status.Should().Be(SavedReportSpecWriteStatus.Saved);
        again.Status.Should().Be(SavedReportSpecWriteStatus.Saved);
        (await repository.GetAsync(created.Id))!.UpdatedAt.Should().Be(again.Report!.UpdatedAt, "what a save returns is what a read returns");
    }

    [Fact]
    public async Task A_stale_updated_at_writes_nothing_and_an_absent_one_writes()
    {
        var repository = await database.TenantAsync();
        var created = (await repository.CreateAsync("Mine", Spec, 1, null)).Report!;
        await repository.UpdateAsync(created.Id, "Theirs", null, null, created.UpdatedAt);

        var stale = await repository.UpdateAsync(created.Id, "Mine again", Spec, 1, created.UpdatedAt);
        (await repository.GetAsync(created.Id))!.Name.Should().Be("Theirs", "the stale write changed nothing");
        var blind = await repository.UpdateAsync(created.Id, "Mine again", null, null);

        stale.Status.Should().Be(SavedReportSpecWriteStatus.Changed);
        stale.Report.Should().BeNull();
        blind.Status.Should().Be(SavedReportSpecWriteStatus.Saved);
        (await repository.GetAsync(created.Id))!.Name.Should().Be("Mine again");
    }

    [Fact]
    public async Task Of_two_writes_that_read_the_same_updated_at_one_wins()
    {
        var repository = await database.TenantAsync();
        var created = (await repository.CreateAsync("Mine", Spec, 1, null)).Report!;

        var writes = await Task.WhenAll(Enumerable.Range(0, 4).Select(i =>
            Task.Run(() => repository.UpdateAsync(created.Id, $"Writer {i}", null, null, created.UpdatedAt))));

        writes.Count(w => w.Status == SavedReportSpecWriteStatus.Saved).Should().Be(1);
        writes.Count(w => w.Status == SavedReportSpecWriteStatus.Changed).Should().Be(3);
    }

    [Fact]
    public async Task A_save_whose_commit_reports_failure_but_landed_is_saved_though_a_later_update_followed()
    {
        var tenant = await database.SeedTenantAsync();
        var later = database.Repository(tenant);
        var created = (await later.CreateAsync("Mine", Spec, 1, null)).Report!;
        var fault = new FirstTransactionFault(
            TransactionFault.AfterCommit, () => later.UpdateAsync(created.Id, "Later", null, null));

        var saved = await database.RepositoryLosingItsCommit(tenant, fault)
            .UpdateAsync(created.Id, "Renamed", null, null, created.UpdatedAt);

        fault.Fired.Should().BeTrue();
        saved.Status.Should().Be(SavedReportSpecWriteStatus.Saved);
        (await later.GetAsync(created.Id))!.Name.Should().Be("Later");
    }

    [Fact]
    public async Task A_save_whose_commit_was_rolled_back_is_saved_by_its_replay()
    {
        var tenant = await database.SeedTenantAsync();
        var repository = database.Repository(tenant);
        var created = (await repository.CreateAsync("Mine", Spec, 1, null)).Report!;
        var fault = new FirstTransactionFault(TransactionFault.BeforeCommit);

        var saved = await database.RepositoryLosingItsCommit(tenant, fault)
            .UpdateAsync(created.Id, "Renamed", null, null, created.UpdatedAt);

        fault.Fired.Should().BeTrue();
        saved.Status.Should().Be(SavedReportSpecWriteStatus.Saved);
        (await repository.GetAsync(created.Id))!.Name.Should().Be("Renamed");
    }
}
