using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Interceptors;
using Nocturne.Tests.Shared.Infrastructure;
using Npgsql;

namespace Nocturne.Infrastructure.Data.Tests.Migrations;

/// <summary>
/// <c>migrate --require-overlap-safe</c> applies only migrations declared overlap-safe. It checks the
/// pending migrations before the first batch, and EF's migrator checks them again inside its migration
/// lock (<see cref="OverlapSafeMigrator"/>), so a migration that became pending after the check is
/// refused as well.
/// </summary>
[Trait("Category", "Integration")]
public class RequireOverlapSafeTests(RequireOverlapSafeTests.Databases databases)
    : IClassFixture<RequireOverlapSafeTests.Databases>
{
    private static readonly string[] All = ReadMigrations();

    /// <summary>
    /// A database a migration short, whose pending migration is declared safe, and one two short, whose
    /// first pending migration is not. Each test that changes one has it to itself.
    /// </summary>
    public sealed class Databases() : MigratedDatabase("overlap_safe")
    {
        public string OneShort { get; private set; } = string.Empty;
        public string TwoShort { get; private set; } = string.Empty;

        public override async Task InitializeAsync()
        {
            await base.InitializeAsync();
            OneShort = (await SharedPostgres.CreateDatabaseAtMigrationAsync(All[^2], "overlap_safe_one_short"))
                .MigratorConnectionString;
            TwoShort = (await SharedPostgres.CreateDatabaseAtMigrationAsync(All[^3], "overlap_safe_two_short"))
                .MigratorConnectionString;
        }
    }

    [Fact]
    public async Task Applies_a_pending_migration_declared_safe()
    {
        MigrationPlan.IsDeclaredSafe(Type(All[^1])).Should().BeTrue("the newest migration is the case this test needs");
        await Migrate(databases.OneShort);

        (await HistoryAsync(databases.OneShort)).Should().Contain(All[^1]);
    }

    [Fact]
    public async Task Refuses_a_pending_migration_not_declared_safe_and_applies_nothing()
    {
        MigrationPlan.IsDeclaredSafe(Type(All[^2])).Should().BeFalse("the migration before the newest is the case this test needs");
        var migrate = () => Migrate(databases.TwoShort);

        await migrate.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage($"--require-overlap-safe: 1 pending migration(s)*{All[^2]}*Nothing was changed.");
        (await HistoryAsync(databases.TwoShort)).Should().NotContain(All[^2]).And.NotContain(All[^1]);
    }

    [Fact]
    public async Task The_migrator_refuses_inside_its_lock_what_the_first_check_did_not_see()
    {
        await using var dataSource = new NpgsqlDataSourceBuilder(databases.TwoShort).Build();
        using var context = DatabaseInitializationExtensions.CreateMigratorContext(
            dataSource, new TenantConnectionInterceptor(), NullLogger.Instance, requireOverlapSafe: true);

        var migrate = () => context.Database.MigrateAsync();

        await migrate.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage($"--require-overlap-safe: 1 pending migration(s)*{All[^2]}*This batch applied nothing.");
        (await HistoryAsync(databases.TwoShort)).Should().NotContain(All[^2]).And.NotContain(All[^1]);
    }

    private static Task<IReadOnlyList<string>> Migrate(string migratorConnectionString) =>
        DatabaseInitializationExtensions.RunMigrationsAsync(
            migratorConnectionString, NullLogger.Instance, new TenantConnectionInterceptor(),
            refuseAhead: true, lockRetry: null, requireOverlapSafe: true);

    private static System.Reflection.TypeInfo Type(string id)
    {
        using var context = new NocturneDbContext(new DbContextOptionsBuilder<NocturneDbContext>()
            .UseNpgsql(npgsql => npgsql.UseNocturneMigrations())
            .Options);
        return context.GetService<Microsoft.EntityFrameworkCore.Migrations.IMigrationsAssembly>().Migrations[id];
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
