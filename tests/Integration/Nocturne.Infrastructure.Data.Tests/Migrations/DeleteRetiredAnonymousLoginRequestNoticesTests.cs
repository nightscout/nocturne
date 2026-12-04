using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.Infrastructure.Data.Tests.Migrations;

/// <summary>
/// Runs <c>DeleteRetiredAnonymousLoginRequestNotices</c> on a real PostgreSQL as the migrator over notices
/// stored in two tenants before it: every notice of the retired type is gone, in each tenant, and every
/// notice of another type stays.
/// </summary>
public class DeleteRetiredAnonymousLoginRequestNoticesFixture : IAsyncLifetime
{
    private const string PriorMigration = "20261129120632_DropLoginCodePurposeDefault";
    private const string Retired = "passkey.anonymous_login_request";
    private const string Kept = "membership.requested";

    internal static readonly Guid TenantA = Guid.Parse("a1111111-1111-7111-8111-111111114213");
    internal static readonly Guid TenantB = Guid.Parse("b2222222-2222-7222-8222-222222224213");

    private string _migrator = string.Empty;

    internal Dictionary<Guid, List<string>> TypesBefore { get; } = [];
    internal Dictionary<Guid, List<string>> TypesAfter { get; } = [];

    public async Task InitializeAsync()
    {
        var database = await SharedPostgres.CreateDatabaseAtMigrationAsync(PriorMigration, "delete_retired_login_notices");
        _migrator = database.MigratorConnectionString;

        foreach (var tenant in new[] { TenantA, TenantB })
        {
            await NpgsqlTestCommands.SeedTenantAsync(_migrator, tenant, $"retired-notice-{tenant:N}", "retired-notice");
            await InsertNoticeAsync(tenant, Retired);
            await InsertNoticeAsync(tenant, Retired);
            await InsertNoticeAsync(tenant, Kept);
        }

        foreach (var tenant in new[] { TenantA, TenantB })
            TypesBefore[tenant] = await TypesOfAsync(tenant);

        await using (var context = new NocturneDbContext(TestContexts.MigrationsOptions(_migrator)))
            await context.GetService<IMigrator>().MigrateAsync();

        foreach (var tenant in new[] { TenantA, TenantB })
            TypesAfter[tenant] = await TypesOfAsync(tenant);
    }

    public Task DisposeAsync() => Task.CompletedTask;

    private Task InsertNoticeAsync(Guid tenant, string type) => NpgsqlTestCommands.ExecuteAsTenantAsync(_migrator, tenant, $"""
        INSERT INTO in_app_notifications (id, tenant_id, user_id, type, category, urgency, title, created_at, is_archived)
        VALUES ('{Guid.CreateVersion7()}', '{tenant}', 'owner', '{type}', 'ActionRequired', 'Info', 'notice', now(), false)
        """);

    private Task<List<string>> TypesOfAsync(Guid tenant) => NpgsqlTestCommands.QueryAsTenantAsync(
        _migrator, tenant, "SELECT type FROM in_app_notifications ORDER BY type", r => r.GetString(0));
}

[Trait("Category", "Integration")]
public class DeleteRetiredAnonymousLoginRequestNoticesTests(DeleteRetiredAnonymousLoginRequestNoticesFixture fixture)
    : IClassFixture<DeleteRetiredAnonymousLoginRequestNoticesFixture>
{
    [Theory]
    [MemberData(nameof(Tenants))]
    public void Each_tenant_held_the_retired_notices_before_the_migration(Guid tenant) =>
        fixture.TypesBefore[tenant].Should().Equal("membership.requested", "passkey.anonymous_login_request", "passkey.anonymous_login_request");

    [Theory]
    [MemberData(nameof(Tenants))]
    public void The_retired_notices_are_gone_from_each_tenant_and_the_others_remain(Guid tenant) =>
        fixture.TypesAfter[tenant].Should().Equal("membership.requested");

    public static TheoryData<Guid> Tenants() => new()
    {
        DeleteRetiredAnonymousLoginRequestNoticesFixture.TenantA,
        DeleteRetiredAnonymousLoginRequestNoticesFixture.TenantB,
    };
}
