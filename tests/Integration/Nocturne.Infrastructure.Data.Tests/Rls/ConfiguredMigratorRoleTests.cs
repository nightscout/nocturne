using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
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
public sealed class ConfiguredMigratorRoleTests() : MigratedDatabase("configured_migrator")
{
    private const string Table = "body_weights";

    private readonly string _role = $"nocturne-migrator-{Guid.NewGuid():N}";

    public override async Task InitializeAsync()
    {
        await base.InitializeAsync();
        // Not REASSIGN OWNED, which takes every other database of the shared server too.
        await ExecuteAsync($"""
            CREATE ROLE "{_role}" LOGIN NOSUPERUSER NOBYPASSRLS PASSWORD 'configured-role-test-only';
            ALTER TABLE {Table} OWNER TO "{_role}";
            """);
    }

    public override async Task DisposeAsync()
    {
        await ExecuteAsync($"""
            ALTER TABLE {Table} OWNER TO nocturne_migrator;
            DROP OWNED BY "{_role}";
            DROP ROLE "{_role}";
            """);
        await base.DisposeAsync();
    }

    [Fact]
    public async Task TheChecksPassForTheRoleThatOwnsTheTables()
    {
        await ExecuteAsync(
            $"""ALTER DEFAULT PRIVILEGES FOR ROLE "{_role}" IN SCHEMA public GRANT SELECT ON TABLES TO nocturne_app;""");

        await Verify(_role).Should().NotThrowAsync();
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
        await using var provider = TestContexts.BuildProvider(AppConnectionString);
        var migrator = new NpgsqlConnectionStringBuilder(MigratorConnectionString) { Username = _role };

        var validate = () => provider.ValidateDatabaseConfigurationAsync(migrator.ConnectionString);

        (await validate.Should().ThrowAsync<InvalidOperationException>("only one table is this role's"))
            .Which.Message.Should().Contain($"must be owned by '{_role}'").And.NotContain($"{Table} (");
    }

    private Func<Task> Verify(string migratorRole) => async () =>
    {
        await using var connection = new NpgsqlConnection(AppConnectionString);
        await DatabaseInitializationExtensions.VerifyRlsAsync(connection, [Table], migratorRole, NullLogger.Instance);
    };

    private async Task ExecuteAsync(string sql)
    {
        await using var connection = new NpgsqlConnection(SuperuserConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }
}
