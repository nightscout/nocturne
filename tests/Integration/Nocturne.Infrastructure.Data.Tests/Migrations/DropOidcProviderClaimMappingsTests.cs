using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.Infrastructure.Data.Tests.Migrations;

/// <summary>
/// Runs <c>DropOidcProviderClaimMappings</c> on a real PostgreSQL as the migrator, up and down, over a plain
/// OAuth2 provider stored before it with claim mappings of both kinds.
/// </summary>
public class DropOidcProviderClaimMappingsFixture : IAsyncLifetime
{
    private const string PriorMigration = "20261226052455_LeadEveryRecordIndexWithTheTenant";
    private const string MigrationUnderTest = "20261226092152_DropOidcProviderClaimMappings";
    private const string WithoutTheColumn = "SELECT (to_jsonb(p) - 'claim_mappings')::text FROM oidc_providers p";

    internal string Before { get; private set; } = string.Empty;

    internal string AfterUp { get; private set; } = string.Empty;

    internal long ColumnsAfterUp { get; private set; }

    internal string AfterDown { get; private set; } = string.Empty;

    internal string MappingsAfterDown { get; private set; } = string.Empty;

    internal (string Type, string Nullable, string Default) ColumnAfterDown { get; private set; }

    public async Task InitializeAsync()
    {
        var database = await SharedPostgres.CreateDatabaseAtMigrationAsync(PriorMigration, "drop_oidc_claim_mappings");
        var migrator = database.MigratorConnectionString;
        await NpgsqlTestCommands.ExecuteAsync(migrator, """
            INSERT INTO oidc_providers (id, name, issuer_url, client_id, client_secret_encrypted, provider_type, oauth2_settings,
                scopes, claim_mappings, default_roles, is_enabled, display_order, icon, button_color, created_at, updated_at)
            VALUES (gen_random_uuid(), 'Stored', 'https://stored.example', 'nocturne', '\x010203', 'oauth2',
                '{"ClaimMappings": {"sub": "id"}}', '["read:user"]', '{"name": "display_name"}', '["readable"]', false, 7,
                'github', '#112233', '2026-11-01Z', '2026-11-02Z');
            """);
        Before = await NpgsqlTestCommands.ScalarAsync<string>(migrator, WithoutTheColumn);

        await MigrateToAsync(migrator, MigrationUnderTest);
        AfterUp = await NpgsqlTestCommands.ScalarAsync<string>(migrator, "SELECT to_jsonb(p)::text FROM oidc_providers p");
        ColumnsAfterUp = await NpgsqlTestCommands.ScalarAsync<long>(migrator,
            "SELECT count(*) FROM information_schema.columns WHERE table_name = 'oidc_providers' AND column_name = 'claim_mappings'");

        await MigrateToAsync(migrator, PriorMigration);
        AfterDown = await NpgsqlTestCommands.ScalarAsync<string>(migrator, WithoutTheColumn);
        MappingsAfterDown = await NpgsqlTestCommands.ScalarAsync<string>(migrator, "SELECT claim_mappings::text FROM oidc_providers");
        ColumnAfterDown = (await NpgsqlTestCommands.QueryAsync(migrator, """
            SELECT data_type, is_nullable, column_default FROM information_schema.columns
            WHERE table_name = 'oidc_providers' AND column_name = 'claim_mappings'
            """, r => (r.GetString(0), r.GetString(1), r.GetString(2)))).Single();
    }

    public Task DisposeAsync() => Task.CompletedTask;

    private static async Task MigrateToAsync(string migrator, string target)
    {
        await using var context = new NocturneDbContext(TestContexts.MigrationsOptions(migrator));
        await context.GetService<IMigrator>().MigrateAsync(target);
    }
}

[Trait("Category", "Integration")]
public class DropOidcProviderClaimMappingsTests(DropOidcProviderClaimMappingsFixture fixture)
    : IClassFixture<DropOidcProviderClaimMappingsFixture>
{
    [Fact]
    public void Up_removes_the_column_and_keeps_every_other_value()
    {
        fixture.ColumnsAfterUp.Should().Be(0);
        fixture.Before.Should().Contain("ClaimMappings", "the OAuth2 settings of the row name their own map");
        fixture.AfterUp.Should().Be(fixture.Before);
    }

    [Fact]
    public void Down_adds_the_column_again_empty_and_keeps_every_other_value()
    {
        fixture.ColumnAfterDown.Should().Be(("jsonb", "NO", "'{}'::jsonb"));
        fixture.MappingsAfterDown.Should().Be("{}");
        fixture.AfterDown.Should().Be(fixture.Before);
    }
}
