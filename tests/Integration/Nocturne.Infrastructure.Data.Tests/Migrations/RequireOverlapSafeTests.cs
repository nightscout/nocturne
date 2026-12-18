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
/// refused as well. The cases are the newest migration declared safe and the newest one not declared
/// safe, whatever their places among the migrations.
/// </summary>
[Trait("Category", "Integration")]
public class RequireOverlapSafeTests(RequireOverlapSafeTests.Databases databases)
    : IClassFixture<RequireOverlapSafeTests.Databases>
{
    private static readonly string[] All = ReadMigrations();

    private static readonly string Safe = All.Last(id => MigrationPlan.IsDeclaredSafe(Type(id)));

    private static readonly string NotSafe = All.Last(id => !MigrationPlan.IsDeclaredSafe(Type(id)));

    /// <summary>
    /// A database just before <see cref="Safe"/>, and one just before <see cref="NotSafe"/>. Each test
    /// that changes one has it to itself.
    /// </summary>
    public sealed class Databases() : MigratedDatabase("overlap_safe")
    {
        public string BeforeSafe { get; private set; } = string.Empty;
        public string BeforeNotSafe { get; private set; } = string.Empty;

        public override async Task InitializeAsync()
        {
            await base.InitializeAsync();
            BeforeSafe = (await SharedPostgres.CreateDatabaseAtMigrationAsync(Before(Safe), "overlap_safe_before_safe"))
                .MigratorConnectionString;
            BeforeNotSafe = (await SharedPostgres.CreateDatabaseAtMigrationAsync(Before(NotSafe), "overlap_safe_before_not_safe"))
                .MigratorConnectionString;
        }
    }

    [Fact]
    public async Task Applies_a_pending_migration_declared_safe()
    {
        await using var dataSource = new NpgsqlDataSourceBuilder(databases.BeforeSafe).Build();
        using var context = DatabaseInitializationExtensions.CreateMigratorContext(
            dataSource, new TenantConnectionInterceptor(), NullLogger.Instance, ceiling: Safe, requireOverlapSafe: true);

        await context.Database.MigrateAsync();

        (await HistoryAsync(databases.BeforeSafe)).Should().Contain(Safe);
    }

    [Fact]
    public async Task Refuses_a_pending_migration_not_declared_safe_and_applies_nothing()
    {
        var migrate = () => Migrate(databases.BeforeNotSafe);

        await migrate.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage($"--require-overlap-safe: * pending migration(s)*{NotSafe}*Nothing was changed.");
        (await HistoryAsync(databases.BeforeNotSafe)).Should().NotContain(All.SkipWhile(id => id != NotSafe));
    }

    [Fact]
    public async Task The_migrator_refuses_inside_its_lock_what_the_first_check_did_not_see()
    {
        await using var dataSource = new NpgsqlDataSourceBuilder(databases.BeforeNotSafe).Build();
        using var context = DatabaseInitializationExtensions.CreateMigratorContext(
            dataSource, new TenantConnectionInterceptor(), NullLogger.Instance, requireOverlapSafe: true);

        var migrate = () => context.Database.MigrateAsync();

        await migrate.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage($"--require-overlap-safe: * pending migration(s)*{NotSafe}*This batch applied nothing.");
        (await HistoryAsync(databases.BeforeNotSafe)).Should().NotContain(All.SkipWhile(id => id != NotSafe));
    }

    private static Task<IReadOnlyList<string>> Migrate(string migratorConnectionString) =>
        DatabaseInitializationExtensions.RunMigrationsAsync(
            migratorConnectionString, NullLogger.Instance, new TenantConnectionInterceptor(),
            refuseAhead: true, lockRetry: null, requireOverlapSafe: true);

    private static string Before(string id) => All[Array.IndexOf(All, id) - 1];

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
