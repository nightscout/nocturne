using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Interceptors;
using Nocturne.Tests.Shared.Infrastructure;
using Nocturne.Tests.Shared.Logging;
using Npgsql;

namespace Nocturne.Infrastructure.Data.Tests.Migrations;

/// <summary>
/// <see cref="DatabaseInitializationExtensions.VerifyMigratedAsync"/>, the start of an instance whose
/// migrations run as their own step: it starts on a database that has every migration, and refuses
/// one that lacks any without changing it. A database a newer build migrated is reported, by it and by
/// <see cref="DatabaseInitializationExtensions.RunMigrationsAsync(string, ILogger, TenantConnectionInterceptor, bool, LockRetry?, CancellationToken)"/>,
/// which refuses it for the <c>migrate</c> step. An applied migration older than the build that the
/// build does not have was removed from the codebase: it is named, and the database is not ahead.
/// </summary>
[Trait("Category", "Integration")]
public class VerifyMigratedTests(VerifyMigratedTests.Databases databases)
    : IClassFixture<VerifyMigratedTests.Databases>
{
    private static readonly string[] All = ReadMigrations();

    private const string FromANewerBuild = "29990101000000_FromANewerBuild";

    /// <summary>A migration the baseline replaced, which a database migrated before the squash still lists.</summary>
    private const string Squashed = "20250101000000_Squashed";

    /// <summary>After the baseline and before the build's newest: it ran, then was folded away.</summary>
    private const string FoldedAway = "20261101000000_FoldedAway";

    /// <summary>
    /// A migrated database, one a migration short of it, one with no schema, one whose history also
    /// holds a squashed migration and one a newer build applied, and one whose history also holds a
    /// migration that was removed from the codebase.
    /// </summary>
    public sealed class Databases() : MigratedDatabase("verify_migrated")
    {
        public string OneShort { get; private set; } = string.Empty;
        public string Empty { get; private set; } = string.Empty;
        public string Ahead { get; private set; } = string.Empty;
        public string Removed { get; private set; } = string.Empty;

        public override async Task InitializeAsync()
        {
            await base.InitializeAsync();
            OneShort = (await SharedPostgres.CreateDatabaseAtMigrationAsync(All[^2], "verify_one_short"))
                .MigratorConnectionString;
            Empty = (await SharedPostgres.CreateEmptyDatabaseAsync("verify_empty")).MigratorConnectionString;
            Ahead = (await SharedPostgres.CreateMigratedDatabaseAsync("verify_ahead")).MigratorConnectionString;
            await using var connection = new NpgsqlConnection(Ahead);
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand(
                "INSERT INTO \"__EFMigrationsHistory\" VALUES (@newer, '11.0.0'), (@squashed, '10.0.0')", connection);
            command.Parameters.AddWithValue("newer", FromANewerBuild);
            command.Parameters.AddWithValue("squashed", Squashed);
            await command.ExecuteNonQueryAsync();

            Removed = (await SharedPostgres.CreateMigratedDatabaseAsync("verify_removed")).MigratorConnectionString;
            await using var removed = new NpgsqlConnection(Removed);
            await removed.OpenAsync();
            await using var insert = new NpgsqlCommand(
                "INSERT INTO \"__EFMigrationsHistory\" VALUES (@folded, '11.0.0')", removed);
            insert.Parameters.AddWithValue("folded", FoldedAway);
            await insert.ExecuteNonQueryAsync();
        }
    }

    [Fact]
    public async Task A_database_with_every_migration_passes()
    {
        var verify = () => Verify(databases.MigratorConnectionString);

        await verify.Should().NotThrowAsync();
    }

    [Fact]
    public async Task A_database_lacking_a_migration_is_refused_and_left_as_it_was()
    {
        var verify = () => Verify(databases.OneShort);

        await verify.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage($"*StartupMigrations is Verify*1 migration(s)*{All[^1]}*`migrate`*Nothing was changed.");
        (await HistoryAsync(databases.OneShort)).Should().NotContain(All[^1]).And.Contain(All[^2]);
    }

    [Fact]
    public async Task A_database_with_no_schema_is_refused_and_given_none()
    {
        var verify = () => Verify(databases.Empty);

        await verify.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage($"*{All.Length} migration(s)*{All[0]} to {All[^1]}*");
        (await TableCountAsync(databases.Empty)).Should().Be(0);
    }

    [Fact]
    public async Task A_database_a_newer_build_migrated_passes_and_is_reported()
    {
        var ahead = await Verify(databases.Ahead);

        ahead.Should().Equal([FromANewerBuild], "a migration the baseline replaced is not a newer build's");
    }

    [Fact]
    public async Task A_database_with_every_migration_reports_none_ahead()
    {
        (await Verify(databases.MigratorConnectionString)).Should().BeEmpty();
    }

    [Fact]
    public async Task A_start_that_applies_migrations_reports_a_database_a_newer_build_migrated()
    {
        var ahead = await DatabaseInitializationExtensions.RunMigrationsAsync(
            databases.Ahead, NullLogger.Instance, new TenantConnectionInterceptor());

        ahead.Should().Equal([FromANewerBuild]);
    }

    [Fact]
    public async Task The_migrate_step_refuses_a_database_a_newer_build_migrated()
    {
        var migrate = () => DatabaseInitializationExtensions.RunMigrationsAsync(
            databases.Ahead, NullLogger.Instance, new TenantConnectionInterceptor(),
            refuseAhead: true, lockRetry: null);

        await migrate.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage($"*1 migration(s) newer than this build ({FromANewerBuild})*`migrate`*Nothing was changed.");
    }

    [Fact]
    public void The_migration_that_stands_for_a_removed_one_sits_between_the_baseline_and_the_newest()
    {
        string.CompareOrdinal(FoldedAway, All[0]).Should().BePositive();
        string.CompareOrdinal(FoldedAway, All[^1]).Should().BeNegative();
    }

    [Fact]
    public async Task A_start_that_applies_migrations_names_a_removed_migration_and_does_not_call_the_database_ahead()
    {
        var logger = new ListLogger();

        var ahead = await DatabaseInitializationExtensions.RunMigrationsAsync(
            databases.Removed, logger, new TenantConnectionInterceptor());

        ahead.Should().BeEmpty("only a newer build's migration leaves the policies and the passes to that build");
        logger.Warnings.Should().ContainSingle(w => w.Contains(FoldedAway) && w.Contains("removed"));
    }

    [Fact]
    public async Task A_Verify_start_names_a_removed_migration_and_does_not_call_the_database_ahead()
    {
        var logger = new ListLogger();

        var ahead = await DatabaseInitializationExtensions.VerifyMigratedAsync(
            databases.Removed, logger, new TenantConnectionInterceptor());

        ahead.Should().BeEmpty();
        logger.Warnings.Should().ContainSingle(w => w.Contains(FoldedAway));
    }

    [Fact]
    public async Task The_migrate_step_runs_on_a_database_that_holds_a_removed_migration()
    {
        var migrate = () => DatabaseInitializationExtensions.RunMigrationsAsync(
            databases.Removed, NullLogger.Instance, new TenantConnectionInterceptor(),
            refuseAhead: true, lockRetry: null);

        (await migrate.Should().NotThrowAsync()).Which.Should().BeEmpty();
    }

    private static Task<IReadOnlyList<string>> Verify(string migratorConnectionString) =>
        DatabaseInitializationExtensions.VerifyMigratedAsync(
            migratorConnectionString, NullLogger.Instance, new TenantConnectionInterceptor());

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

    private static async Task<long> TableCountAsync(string connectionString)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            "SELECT count(*) FROM pg_tables WHERE schemaname = 'public'", connection);
        return (long)(await command.ExecuteScalarAsync())!;
    }
}
