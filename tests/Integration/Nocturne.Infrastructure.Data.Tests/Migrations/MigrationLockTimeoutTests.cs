using System.Diagnostics;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Interceptors;
using Nocturne.Tests.Shared.Infrastructure;
using Npgsql;

namespace Nocturne.Infrastructure.Data.Tests.Migrations;

/// <summary>
/// The <c>migrate</c> step beside a serving version: a migration waits for its table's lock a bounded
/// time (<see cref="LockRetry"/>), so it cannot queue that version's reads and writes behind a long
/// transaction, and a run that gave up leaves the history as it was.
/// </summary>
[Trait("Category", "Integration")]
public class MigrationLockTimeoutTests(MigrationLockTimeoutTests.Databases databases)
    : IClassFixture<MigrationLockTimeoutTests.Databases>
{
    private static readonly LockRetry Fast = new(TimeSpan.FromMilliseconds(200), 2, TimeSpan.FromMilliseconds(50));

    private static readonly string[] All = ReadMigrations();

    /// <summary>A migrated database, and one a migration short of it.</summary>
    public sealed class Databases() : MigratedDatabase("lock_timeout")
    {
        public string OneShort { get; private set; } = string.Empty;

        public override async Task InitializeAsync()
        {
            await base.InitializeAsync();
            OneShort = (await SharedPostgres.CreateDatabaseAtMigrationAsync(All[^2], "lock_timeout_one_short"))
                .MigratorConnectionString;
        }
    }

    [Fact]
    public async Task The_timeout_is_set_inside_each_transaction_and_nowhere_else()
    {
        await using var dataSource = new NpgsqlDataSourceBuilder(databases.MigratorConnectionString).Build();
        using var context = DatabaseInitializationExtensions.CreateMigratorContext(
            dataSource, new TenantConnectionInterceptor(), NullLogger.Instance, lockRetry: Fast);

        await context.Database.OpenConnectionAsync();
        await using (var transaction = await context.Database.BeginTransactionAsync())
        {
            (await ShowLockTimeoutAsync(context, transaction)).Should().Be("200ms");
            await transaction.CommitAsync();
        }

        (await ShowLockTimeoutAsync(context, null)).Should().Be("0", "a concurrent index build outside a transaction waits on purpose");
    }

    /// <remarks>
    /// The held lock is on the history table, which every migration writes its row to, so the test does
    /// not depend on what the newest migration changes. A <c>SHARE</c> lock lets the history be read and
    /// blocks the write, as a long transaction on a table blocks a migration's DDL.
    /// </remarks>
    [Fact(Timeout = 120_000)]
    public async Task A_migration_whose_table_another_session_holds_gives_up_after_a_bounded_wait_and_a_rerun_applies_it()
    {
        var oneShort = databases.OneShort;

        await using (var holder = new NpgsqlConnection(oneShort))
        {
            await holder.OpenAsync();
            await using var holding = await holder.BeginTransactionAsync();
            await using (var lockTable = new NpgsqlCommand("LOCK TABLE \"__EFMigrationsHistory\" IN SHARE MODE", holder, holding))
                await lockTable.ExecuteNonQueryAsync();

            var clock = Stopwatch.StartNew();
            var migrate = () => Migrate(oneShort);

            await migrate.Should().ThrowAsync<InvalidOperationException>()
                .WithMessage("The migrations could not take a table lock in 2 attempts*");
            clock.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(30));
            (await HistoryAsync(oneShort)).Should().NotContain(All[^1]);
        }

        await Migrate(oneShort);

        (await HistoryAsync(oneShort)).Should().Contain(All[^1]);
    }

    private static Task<IReadOnlyList<string>> Migrate(string migratorConnectionString) =>
        DatabaseInitializationExtensions.RunMigrationsAsync(
            migratorConnectionString, NullLogger.Instance, new TenantConnectionInterceptor(), refuseAhead: true, lockRetry: Fast);

    private static async Task<string> ShowLockTimeoutAsync(DbContext context, IDbContextTransaction? transaction)
    {
        await using var command = context.Database.GetDbConnection().CreateCommand();
        command.Transaction = transaction?.GetDbTransaction();
        command.CommandText = "SHOW lock_timeout";
        return (string)(await command.ExecuteScalarAsync())!;
    }

    private static string[] ReadMigrations()
    {
        using var context = new NocturneDbContext(new DbContextOptionsBuilder<NocturneDbContext>()
            .UseNpgsql(npgsql => npgsql.UseNocturneMigrations())
            .Options);
        return [.. context.Database.GetMigrations()];
    }

    private static async Task<List<string>> HistoryAsync(string connectionString)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("SELECT \"MigrationId\" FROM \"__EFMigrationsHistory\"", connection);
        await using var reader = await command.ExecuteReaderAsync();
        var applied = new List<string>();
        while (await reader.ReadAsync())
        {
            applied.Add(reader.GetString(0));
        }

        return applied;
    }
}
