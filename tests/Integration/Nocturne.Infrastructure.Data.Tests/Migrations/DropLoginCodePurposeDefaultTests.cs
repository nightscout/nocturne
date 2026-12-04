using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Nocturne.Tests.Shared.Infrastructure;
using Npgsql;

namespace Nocturne.Infrastructure.Data.Tests.Migrations;

/// <summary>
/// Runs <c>DropLoginCodePurposeDefault</c> on a real PostgreSQL as the migrator over login codes stored
/// before it: the code that omitted its purpose took the default the baseline gave it, and the migration
/// leaves every stored purpose as it was and refuses a code that names none. Down gives the default back.
/// </summary>
public class DropLoginCodePurposeDefaultFixture : IAsyncLifetime
{
    private const string PriorMigration = "20261129091337_DropUnreadCorrelationIdIndexes";
    private const string MigrationUnderTest = "20261129120632_DropLoginCodePurposeDefault";

    internal static readonly Guid Tenant = Guid.Parse("a1111111-1111-7111-8111-111111114644");
    internal static readonly Guid Subject = Guid.Parse("b1111111-1111-7111-8111-111111114644");
    internal static readonly Guid Named = Guid.Parse("c1111111-1111-7111-8111-111111114644");
    internal static readonly Guid Defaulted = Guid.Parse("c2222222-2222-7222-8222-222222224644");

    internal string Migrator { get; private set; } = string.Empty;

    internal bool DefaultBeforeTheMigration { get; private set; }

    internal Dictionary<Guid, string> After { get; private set; } = [];

    internal string? SqlStateOfACodeWithNoPurpose { get; private set; }

    internal string PurposeOfACodeInsertedWithoutOneAfterDown { get; private set; } = string.Empty;

    public async Task InitializeAsync()
    {
        var database = await SharedPostgres.CreateDatabaseAtMigrationAsync(PriorMigration, "drop_login_code_purpose_default");
        Migrator = database.MigratorConnectionString;

        await NpgsqlTestCommands.SeedTenantAsync(Migrator, Tenant);
        await NpgsqlTestCommands.ExecuteAsync(Migrator, $"""
            INSERT INTO subjects (id, name, is_active, is_system_subject, created_at, updated_at, approval_status)
            VALUES ('{Subject}', 'login-code-purpose', true, false, now(), now(), 'Approved');
            """);
        await InsertCodeAsync(Named, "purpose, ", "'Recovery', ");
        await InsertCodeAsync(Defaulted, "", "");
        DefaultBeforeTheMigration = (await NpgsqlTestCommands.QueryAsTenantAsync(
            Migrator,
            Tenant,
            $"SELECT purpose = 'Login' FROM login_codes WHERE id = '{Defaulted}'",
            r => r.GetBoolean(0))).Single();

        await MigrateToAsync(MigrationUnderTest);
        After = (await NpgsqlTestCommands.QueryAsTenantAsync(
            Migrator,
            Tenant,
            "SELECT id, purpose FROM login_codes",
            r => (Id: r.GetGuid(0), Purpose: r.GetString(1)))).ToDictionary(r => r.Id, r => r.Purpose);

        try
        {
            await InsertCodeAsync(Guid.CreateVersion7(), "", "");
        }
        catch (PostgresException refusal)
        {
            SqlStateOfACodeWithNoPurpose = refusal.SqlState;
        }

        await MigrateToAsync(PriorMigration);
        var afterDown = Guid.CreateVersion7();
        await InsertCodeAsync(afterDown, "", "");
        PurposeOfACodeInsertedWithoutOneAfterDown = (await NpgsqlTestCommands.QueryAsTenantAsync(
            Migrator,
            Tenant,
            $"SELECT purpose FROM login_codes WHERE id = '{afterDown}'",
            r => r.GetString(0))).Single();
    }

    public Task DisposeAsync() => Task.CompletedTask;

    private async Task MigrateToAsync(string target)
    {
        await using var context = new NocturneDbContext(TestContexts.MigrationsOptions(Migrator));
        await context.GetService<IMigrator>().MigrateAsync(target);
    }

    internal Task<int> InsertCodeAsync(Guid id, string purposeColumn, string purposeValue) =>
        NpgsqlTestCommands.ExecuteAsTenantAsync(Migrator, Tenant, $"""
            INSERT INTO login_codes (id, tenant_id, subject_id, code_hash, expires_at, {purposeColumn}created_at)
            VALUES ('{id}', '{Tenant}', '{Subject}', '{id:N}', now() + interval '1 day', {purposeValue}now())
            """);
}

[Trait("Category", "Integration")]
public class DropLoginCodePurposeDefaultTests(DropLoginCodePurposeDefaultFixture fixture)
    : IClassFixture<DropLoginCodePurposeDefaultFixture>
{
    [Fact]
    public void A_code_that_omitted_its_purpose_took_the_default_before_the_migration() =>
        fixture.DefaultBeforeTheMigration.Should().BeTrue();

    [Fact]
    public void Every_stored_code_keeps_its_purpose()
    {
        fixture.After.Should().BeEquivalentTo(new Dictionary<Guid, string>
        {
            [DropLoginCodePurposeDefaultFixture.Named] = "Recovery",
            [DropLoginCodePurposeDefaultFixture.Defaulted] = "Login",
        });
    }

    [Fact]
    public void A_code_that_names_no_purpose_is_refused() =>
        fixture.SqlStateOfACodeWithNoPurpose.Should().Be(PostgresErrorCodes.NotNullViolation);

    [Fact]
    public void Down_gives_a_code_that_names_no_purpose_the_default_again() =>
        fixture.PurposeOfACodeInsertedWithoutOneAfterDown.Should().Be("Login");
}
