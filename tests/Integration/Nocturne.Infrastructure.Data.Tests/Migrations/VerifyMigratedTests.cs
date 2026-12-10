using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Interceptors;
using Nocturne.Tests.Shared.Infrastructure;
using Npgsql;

namespace Nocturne.Infrastructure.Data.Tests.Migrations;

/// <summary>
/// <see cref="DatabaseInitializationExtensions.VerifyMigratedAsync"/>, the start of an instance whose
/// migrations run as their own step: it starts on a database that has every migration, and refuses
/// one that lacks any without changing it.
/// </summary>
[Trait("Category", "Integration")]
public class VerifyMigratedTests(VerifyMigratedTests.Databases databases)
    : IClassFixture<VerifyMigratedTests.Databases>
{
    private static readonly string[] All = ReadMigrations();

    /// <summary>A migrated database, one a migration short of it, and one with no schema.</summary>
    public sealed class Databases() : MigratedDatabase("verify_migrated")
    {
        public string OneShort { get; private set; } = string.Empty;
        public string Empty { get; private set; } = string.Empty;

        public override async Task InitializeAsync()
        {
            await base.InitializeAsync();
            OneShort = (await SharedPostgres.CreateDatabaseAtMigrationAsync(All[^2], "verify_one_short"))
                .MigratorConnectionString;
            Empty = (await SharedPostgres.CreateEmptyDatabaseAsync("verify_empty")).MigratorConnectionString;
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

    private static Task Verify(string migratorConnectionString) =>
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
