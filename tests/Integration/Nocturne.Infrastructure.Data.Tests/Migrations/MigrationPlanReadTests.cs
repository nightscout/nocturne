using System.Reflection;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Interceptors;
using Nocturne.Tests.Shared.Infrastructure;
using Npgsql;

namespace Nocturne.Infrastructure.Data.Tests.Migrations;

/// <summary>
/// <see cref="DatabaseInitializationExtensions.ReadMigrationPlanAsync"/> reads the migrations a real
/// database lacks, with the declaration each carries, and changes nothing.
/// </summary>
[Trait("Category", "Integration")]
public class MigrationPlanReadTests(MigrationPlanReadTests.Databases databases)
    : IClassFixture<MigrationPlanReadTests.Databases>
{
    private static readonly IReadOnlyDictionary<string, TypeInfo> All = ReadMigrations();
    private static readonly string Last = All.Keys.Max(StringComparer.Ordinal)!;
    private static readonly string OneBeforeLast = All.Keys.Where(id => id != Last).Max(StringComparer.Ordinal)!;

    /// <summary>
    /// A migrated database, one a migration short of it, one with no schema, and one a newer build
    /// migrated.
    /// </summary>
    public sealed class Databases() : MigratedDatabase("plan_migrated")
    {
        public string OneShort { get; private set; } = string.Empty;
        public string Empty { get; private set; } = string.Empty;
        public string Ahead { get; private set; } = string.Empty;

        public override async Task InitializeAsync()
        {
            await base.InitializeAsync();
            OneShort = (await SharedPostgres.CreateDatabaseAtMigrationAsync(OneBeforeLast, "plan_one_short"))
                .MigratorConnectionString;
            Empty = (await SharedPostgres.CreateEmptyDatabaseAsync("plan_empty")).MigratorConnectionString;
            Ahead = (await SharedPostgres.CreateMigratedDatabaseAsync("plan_ahead")).MigratorConnectionString;
            await using var connection = new NpgsqlConnection(Ahead);
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand(
                "INSERT INTO \"__EFMigrationsHistory\" VALUES ('29990101000000_FromANewerBuild', '11.0.0')", connection);
            await command.ExecuteNonQueryAsync();
        }
    }

    [Fact]
    public async Task A_migrated_database_has_nothing_pending_and_is_overlap_safe()
    {
        var plan = await Read(databases.MigratorConnectionString);

        plan.Pending.Should().BeEmpty();
        plan.OverlapSafe.Should().BeTrue();
        plan.LastApplied.Should().Be(Last);
        plan.UnknownApplied.Should().BeEmpty();
    }

    [Fact]
    public async Task A_database_a_newer_build_migrated_names_its_migrations_and_is_not_overlap_safe()
    {
        var plan = await Read(databases.Ahead);

        plan.Pending.Should().BeEmpty();
        plan.UnknownApplied.Should().Equal("29990101000000_FromANewerBuild");
        plan.OverlapSafe.Should().BeFalse();
    }

    [Fact]
    public async Task A_database_a_migration_short_lists_that_migration_with_its_declaration()
    {
        var plan = await Read(databases.OneShort);

        plan.LastApplied.Should().Be(OneBeforeLast);
        plan.Pending.Should().Equal(MigrationPlan.Of(null, [Last], new UnknownMigrations([], []), All).Pending);
        (await HistoryCountAsync(databases.OneShort)).Should().Be(All.Count - 1, "reading the plan applies nothing");
    }

    [Fact]
    public async Task An_empty_database_lists_every_migration_and_is_not_overlap_safe()
    {
        var plan = await Read(databases.Empty);

        plan.LastApplied.Should().BeNull();
        plan.Pending.Select(p => p.Id).Should().Equal(All.Keys.Order(StringComparer.Ordinal));
        plan.Pending[0].Overlap.Should().Be(MigrationOverlap.Undeclared, "the baseline carries no declaration");
        plan.OverlapSafe.Should().BeFalse();
    }

    private static Task<MigrationPlan> Read(string migratorConnectionString) =>
        DatabaseInitializationExtensions.ReadMigrationPlanAsync(
            migratorConnectionString, NullLogger.Instance, new TenantConnectionInterceptor());

    private static IReadOnlyDictionary<string, TypeInfo> ReadMigrations()
    {
        using var context = new NocturneDbContext(new DbContextOptionsBuilder<NocturneDbContext>()
            .UseNpgsql(npgsql => npgsql.UseNocturneMigrations())
            .Options);
        return context.GetService<IMigrationsAssembly>().Migrations;
    }

    private static async Task<long> HistoryCountAsync(string connectionString)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("SELECT count(*) FROM \"__EFMigrationsHistory\"", connection);
        return (long)(await command.ExecuteScalarAsync())!;
    }
}
