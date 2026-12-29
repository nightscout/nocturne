using System.Data.Common;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Nocturne.API.Services.Identity;
using Nocturne.API.Tests.Infrastructure;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Tests.Shared.Infrastructure;
using Npgsql;

namespace Nocturne.API.Tests.Services.Identity;

/// <summary>
/// Deleting a tenant whose history takes longer to delete than one statement may run, on PostgreSQL under the
/// runtime role and its row level security. A trigger makes each deleted row slow, so a small table stands for a large one.
/// </summary>
[Trait("Category", "Integration")]
public class TenantDeletePostgresTests(TenantDeletePostgresTests.Database database)
    : IClassFixture<TenantDeletePostgresTests.Database>
{
    private const int Readings = 4_000;
    private const string StatementTimeout = "3s";

    private static readonly CancellationToken Ct = CancellationToken.None;

    public sealed class Database() : MigratedDatabase("tenant_delete")
    {
        public override async Task InitializeAsync()
        {
            await base.InitializeAsync();
            await NpgsqlTestCommands.ExecuteAsync(MigratorConnectionString, """
                CREATE FUNCTION slow_delete() RETURNS trigger LANGUAGE plpgsql AS
                $$ BEGIN PERFORM pg_sleep(0.001); RETURN OLD; END $$;
                CREATE TRIGGER slow_delete BEFORE DELETE ON sensor_glucose
                    FOR EACH ROW EXECUTE FUNCTION slow_delete();
                """);
        }
    }

    private string RuntimeConnection => new NpgsqlConnectionStringBuilder(database.AppConnectionString)
    {
        Options = $"-c statement_timeout={StatementTimeout}",
    }.ConnectionString;

    private TenantService Service(params IInterceptor[] interceptors) => TestTenantService.Build(
        new SuppliedContextFactory(() => TestContexts.Context(RuntimeConnection, interceptors: interceptors)));

    private async Task<Guid> SeedAsync(int readings)
    {
        var tenant = Guid.CreateVersion7();
        await NpgsqlTestCommands.SeedTenantAsync(database.MigratorConnectionString, tenant);
        await NpgsqlTestCommands.ExecuteAsTenantAsync(database.MigratorConnectionString, tenant, """
            INSERT INTO sensor_glucose (id, tenant_id, timestamp, mgdl, sys_created_at, sys_updated_at)
            SELECT gen_random_uuid(), @tenant, now() - n * interval '5 minutes', 100, now(), now()
            FROM generate_series(1, @count) n
            """, ("tenant", tenant), ("count", readings));
        return tenant;
    }

    private async Task<long> ReadingsOfAsync(Guid tenant) =>
        (await NpgsqlTestCommands.QueryAsTenantAsync(database.MigratorConnectionString, tenant,
            "SELECT count(*) FROM sensor_glucose WHERE tenant_id = @tenant", r => r.GetInt64(0), ("tenant", tenant))).Single();

    private Task<long> TenantRowsAsync(Guid tenant) => NpgsqlTestCommands.ScalarAsync<long>(
        database.MigratorConnectionString, "SELECT count(*) FROM tenants WHERE id = @tenant", ("tenant", tenant));

    [Fact]
    public async Task A_history_longer_than_one_statement_may_take_is_deleted_and_no_other_tenants()
    {
        var other = await SeedAsync(10);
        var tenant = await SeedAsync(Readings);

        long? leftToTheCascade = null;
        var cascade = new BeforeStatement(
            command => command.CommandText.Contains("DELETE FROM tenants", StringComparison.Ordinal), times: 1,
            async () => leftToTheCascade = await ReadingsOfAsync(tenant), readers: true);

        await Service(cascade).DeleteAsync(tenant, Ct);

        leftToTheCascade.Should().Be(0);
        (await TenantRowsAsync(tenant)).Should().Be(0);
        (await ReadingsOfAsync(tenant)).Should().Be(0);
        (await TenantRowsAsync(other)).Should().Be(1);
        (await ReadingsOfAsync(other)).Should().Be(10);
    }

    [Fact]
    public async Task A_cancelled_delete_keeps_what_it_deleted_and_the_next_call_finishes_it()
    {
        var tenant = await SeedAsync(Readings);
        using var caller = new CancellationTokenSource();
        var givesUp = new AfterDeletes("sensor_glucose", 2, caller.Cancel);

        var cancelled = () => Service(givesUp).DeleteAsync(tenant, caller.Token);

        await cancelled.Should().ThrowAsync<OperationCanceledException>();
        (await ReadingsOfAsync(tenant)).Should().BeInRange(1, Readings - 1);
        (await TenantRowsAsync(tenant)).Should().Be(1);

        await Service().DeleteAsync(tenant, Ct);

        (await ReadingsOfAsync(tenant)).Should().Be(0);
        (await TenantRowsAsync(tenant)).Should().Be(0);
        await Service().Awaiting(s => s.DeleteAsync(tenant, Ct)).Should().ThrowAsync<KeyNotFoundException>(
            "a caller that retries reads this as done");
    }

    [Fact]
    public async Task A_half_deleted_tenant_is_inactive_and_cannot_be_made_active_again()
    {
        var tenant = await SeedAsync(Readings);
        using var caller = new CancellationTokenSource();
        await Service(new AfterDeletes("sensor_glucose", 1, caller.Cancel))
            .Awaiting(s => s.DeleteAsync(tenant, caller.Token)).Should().ThrowAsync<OperationCanceledException>();

        (await Service().GetByIdAsync(tenant, Ct))!.IsActive.Should().BeFalse();
        await Service().Awaiting(s => s.UpdateAsync(tenant, "Back", isActive: true, ct: Ct))
            .Should().ThrowAsync<TenantDeletionStartedException>();
        (await Service().UpdateAsync(tenant, "Renamed", isActive: false, ct: Ct)).IsActive.Should().BeFalse();

        await Service().DeleteAsync(tenant, Ct);
    }

    [Fact]
    public async Task Two_deletes_of_one_tenant_at_once_share_the_work()
    {
        var tenant = await SeedAsync(Readings);

        var both = Task.WhenAll(Service().DeleteAsync(tenant, Ct), Service().DeleteAsync(tenant, Ct));

        await both.WaitAsync(TimeSpan.FromMinutes(1));
        (await ReadingsOfAsync(tenant)).Should().Be(0);
        (await TenantRowsAsync(tenant)).Should().Be(0);
    }

    [Fact]
    public async Task A_row_another_transaction_holds_is_waited_for()
    {
        var tenant = await SeedAsync(20);
        await using var holder = await NpgsqlTestCommands.OpenAsync(database.MigratorConnectionString);
        await holder.PinTenantAsync(tenant);
        await using var held = await holder.BeginTransactionAsync();
        await holder.ExecuteAsync(
            "UPDATE sensor_glucose SET mgdl = 101 WHERE ctid = (SELECT min(ctid) FROM sensor_glucose WHERE tenant_id = @tenant)",
            ("tenant", tenant));
        var delete = Service().DeleteAsync(tenant, Ct);

        await Eventually.UntilAsync("only the held reading to be left", async () => await ReadingsOfAsync(tenant) == 1);
        (await TenantRowsAsync(tenant)).Should().Be(1);
        await held.CommitAsync();

        await delete.WaitAsync(TimeSpan.FromMinutes(1));
        (await TenantRowsAsync(tenant)).Should().Be(0);
    }

    [Fact]
    public async Task A_demo_being_deleted_is_no_longer_the_demo_that_a_reset_provisions_again()
    {
        var tenant = await SeedAsync(0);
        await NpgsqlTestCommands.ExecuteAsync(database.MigratorConnectionString,
            "UPDATE tenants SET is_demo = true, is_active = false, deletion_started_at = now() WHERE id = @tenant", ("tenant", tenant));

        (await new TenantRepository(new SuppliedContextFactory(() => TestContexts.Context(RuntimeConnection)))
            .FindDemoTenantAsync(Ct)).Should().BeNull();
    }

    /// <summary>Runs <paramref name="then"/> once <paramref name="times"/> deletes of <paramref name="table"/> have committed.</summary>
    private sealed class AfterDeletes(string table, int times, Action then) : DbTransactionInterceptor, IDbCommandInterceptor
    {
        private bool _deleted;
        private int _left = times;

        public ValueTask<DbDataReader> ReaderExecutedAsync(
            DbCommand command, CommandExecutedEventData eventData, DbDataReader result, CancellationToken cancellationToken = default)
        {
            _deleted |= command.CommandText.Contains($"DELETE FROM {table}", StringComparison.Ordinal);
            return ValueTask.FromResult(result);
        }

        public override Task TransactionCommittedAsync(
            DbTransaction transaction, TransactionEndEventData eventData, CancellationToken cancellationToken = default)
        {
            if (_deleted && --_left == 0)
                then();
            _deleted = false;
            return Task.CompletedTask;
        }
    }
}
