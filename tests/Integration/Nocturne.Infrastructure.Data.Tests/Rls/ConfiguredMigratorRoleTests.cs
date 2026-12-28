using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.Infrastructure.Data.Configuration;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Tests.Shared.Infrastructure;
using Npgsql;
using Xunit;

namespace Nocturne.Infrastructure.Data.Tests.Rls;

/// <summary>
/// A deployment names its roles as its database requires; an operator that allows no underscore gives
/// the schema to <c>nocturne-migrator</c>. The startup checks hold for the role the migrator connection
/// string names, and for no other.
/// </summary>
[Trait("Category", "Integration")]
public sealed class ConfiguredMigratorRoleTests(ConfiguredMigratorRoleTests.Database database)
    : IClassFixture<ConfiguredMigratorRoleTests.Database>
{
    private const string Table = "body_weights";

    private readonly string _role = database.Role;

    /// <summary>A database whose <see cref="Table"/> belongs to a role with a hyphen in its name.</summary>
    public sealed class Database() : MigratedDatabase("configured_migrator")
    {
        public string Role { get; } = $"nocturne-migrator-{Guid.NewGuid():N}";

        public override async Task InitializeAsync()
        {
            await base.InitializeAsync();
            // Not REASSIGN OWNED, which takes every other database of the shared server too.
            await ExecuteAsync($"""
                CREATE ROLE "{Role}" LOGIN NOSUPERUSER NOBYPASSRLS PASSWORD 'configured-role-test-only';
                ALTER TABLE {Table} OWNER TO "{Role}";
                """);
        }

        public override async Task DisposeAsync()
        {
            await ExecuteAsync($"""
                ALTER TABLE {Table} OWNER TO nocturne_migrator;
                DROP OWNED BY "{Role}";
                DROP ROLE "{Role}";
                """);
            await base.DisposeAsync();
        }

        public async Task ExecuteAsync(string sql)
        {
            await using var connection = new NpgsqlConnection(SuperuserConnectionString);
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand(sql, connection);
            await command.ExecuteNonQueryAsync();
        }
    }

    [Fact]
    public async Task TheChecksPassForTheRoleThatOwnsTheTables()
    {
        var privileges = $"""ALTER DEFAULT PRIVILEGES FOR ROLE "{_role}" IN SCHEMA public""";
        await database.ExecuteAsync($"{privileges} GRANT SELECT ON TABLES TO nocturne_app");
        try
        {
            await Verify(_role).Should().NotThrowAsync();
        }
        finally
        {
            await database.ExecuteAsync($"{privileges} REVOKE SELECT ON TABLES FROM nocturne_app");
        }
    }

    [Fact]
    public async Task AnotherRolesTableIsRefusedByName()
    {
        (await Verify("nocturne_migrator").Should().ThrowAsync<InvalidOperationException>())
            .Which.Message.Should().Contain("must be owned by 'nocturne_migrator'")
            .And.Contain($"{Table} (owner: {_role})");
    }

    [Fact]
    public async Task DefaultPrivilegesOfAnotherRoleDoNotCount()
    {
        (await Verify(_role).Should().ThrowAsync<InvalidOperationException>("nocturne_migrator has them, this role has none"))
            .Which.Message.Should().Contain($"ALTER DEFAULT PRIVILEGES FOR ROLE \"{_role}\"");
    }

    [Fact]
    public async Task TheStartupCheckTakesTheRoleFromTheMigratorConnectionString()
    {
        await using var provider = TestContexts.BuildProvider(database.AppConnectionString);
        var migrator = new NpgsqlConnectionStringBuilder(database.MigratorConnectionString) { Username = _role };

        var validate = () => provider.ValidateDatabaseConfigurationAsync(migrator.ConnectionString);

        (await validate.Should().ThrowAsync<InvalidOperationException>("only one table is this role's"))
            .Which.Message.Should().Contain($"must be owned by '{_role}'").And.NotContain($"{Table} (");
    }

    /// <summary>
    /// Through a data source, which writes its connection string out and reads it again.
    /// </summary>
    [Theory]
    [InlineData("a;Host=evil='\"$x/?#%20 ")]
    [InlineData("abc\n")]
    public async Task ARoleSignsInWithThePasswordOfItsSecret(string secret)
    {
        var stored = secret.TrimEnd('\n').Replace("'", "''", StringComparison.Ordinal);
        await database.ExecuteAsync($"ALTER ROLE \"{_role}\" PASSWORD '{stored}'");
        var named = new NpgsqlConnectionStringBuilder(database.AppConnectionString) { Username = _role, Password = null };

        await using var source = new NpgsqlDataSourceBuilder(PostgresPassword.In(named.ConnectionString, secret)).Build();
        await using var connection = await source.OpenConnectionAsync();
        await using var command = new NpgsqlCommand("SELECT current_user::text", connection);

        (await command.ExecuteScalarAsync()).Should().Be(_role);
    }

    private Func<Task> Verify(string migratorRole) => async () =>
    {
        await using var connection = new NpgsqlConnection(database.AppConnectionString);
        await DatabaseInitializationExtensions.VerifyRlsAsync(connection, [Table], migratorRole, NullLogger.Instance);
    };
}
