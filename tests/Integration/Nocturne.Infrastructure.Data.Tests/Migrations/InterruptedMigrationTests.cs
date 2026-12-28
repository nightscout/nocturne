using System.Data.Common;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.Infrastructure.Data.Tests.Migrations;

/// <summary>
/// Applies the chain and stops each migration that is not atomic once after each of its statements
/// outside a transaction, as a process killed there does; the next boot runs the migration from its start.
/// </summary>
/// <remarks>
/// The tables hold no rows, so a step that fails or writes twice only over rows is not seen here; the
/// migration's own test covers that.
/// </remarks>
[Trait("Category", "Integration")]
public class InterruptedMigrationTests(InterruptedMigrationTests.BeforeTheFirst db)
    : IClassFixture<InterruptedMigrationTests.BeforeTheFirst>
{
    /// <summary>A database at the migration before the first one that is not atomic.</summary>
    public sealed class BeforeTheFirst : IAsyncLifetime
    {
        internal IReadOnlyList<(string Id, string Previous, string[] OutsideTransaction)> NotAtomic { get; } = ReadChain();

        internal string Migrator { get; private set; } = string.Empty;

        public async Task InitializeAsync()
        {
            if (NotAtomic is [var first, ..])
                Migrator = (await SharedPostgres.CreateDatabaseAtMigrationAsync(first.Previous, "interrupted_migrations")).MigratorConnectionString;
        }

        public Task DisposeAsync() => Task.CompletedTask;
    }

    [Fact]
    public async Task A_migration_stopped_after_any_statement_outside_a_transaction_runs_again()
    {
        foreach (var (migration, previous, outsideTransaction) in db.NotAtomic)
        {
            await MigrateAsync(db.Migrator, previous);

            for (var statement = 1; statement <= outsideTransaction.Length; statement++)
            {
                var stopped = () => MigrateAsync(db.Migrator, migration, new StopAfter(outsideTransaction, statement));
                await stopped.Should().ThrowExactlyAsync<StoppedException>(
                    "{0} has to run again after a stop; this run ends at its statement {1} of {2} outside a transaction",
                    migration, statement, outsideTransaction.Length);
            }

            var last = () => MigrateAsync(db.Migrator, migration);
            await last.Should().NotThrowAsync("{0} has to finish after a stop at its last statement outside a transaction", migration);
        }
    }

    private static List<(string Id, string Previous, string[] OutsideTransaction)> ReadChain()
    {
        using var context = new NocturneDbContext(TestContexts.MigrationsOptions("Host=unused"));
        var assembly = context.GetService<IMigrationsAssembly>();
        return assembly.Migrations.Zip(assembly.Migrations.Skip(1), (previous, migration) => (
                migration.Key,
                previous.Key,
                assembly.CreateMigration(migration.Value, context.Database.ProviderName!).UpOperations
                    .OfType<SqlOperation>().Where(o => o.SuppressTransaction).Select(o => o.Sql.Trim()).ToArray()))
            .Where(m => m.Item3.Length > 0)
            .ToList();
    }

    private static async Task MigrateAsync(string connectionString, string target, params IInterceptor[] interceptors)
    {
        var options = new DbContextOptionsBuilder<NocturneDbContext>();
        options.UseMigrations(connectionString).AddInterceptors(interceptors);
        await using var context = new NocturneDbContext(options.Options);
        await context.GetService<IMigrator>().MigrateAsync(target);
    }

    private sealed class StoppedException : Exception;

    /// <summary>
    /// Fails the run once the <paramref name="count"/>th of <paramref name="statements"/> is done. EF's own
    /// commands around a migration run outside a transaction as well and are not counted.
    /// </summary>
    private sealed class StopAfter(string[] statements, int count) : DbCommandInterceptor
    {
        private int _done;

        public override ValueTask<int> NonQueryExecutedAsync(
            DbCommand command, CommandExecutedEventData eventData, int result, CancellationToken cancellationToken = default) =>
            command.Transaction is null && statements.Contains(command.CommandText.Trim()) && ++_done == count ? throw new StoppedException() : new(result);
    }
}
