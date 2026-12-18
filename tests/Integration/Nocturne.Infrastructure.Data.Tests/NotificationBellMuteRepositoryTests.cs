using Microsoft.Extensions.DependencyInjection;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Infrastructure.Data.Tests.Rls;
using Nocturne.Tests.Shared.Infrastructure;
using Npgsql;

namespace Nocturne.Infrastructure.Data.Tests;

/// <summary>
/// The types members turned off in their bell, against real Postgres under the runtime role: each member reads
/// only their own, another tenant reads none, and the table holds one row per member and type.
/// </summary>
[Trait("Category", "Integration")]
[Collection("RLS completeness")]
public class NotificationBellMuteRepositoryTests(RlsCompletenessFixture fx)
{
    private const string Tracker = "tracker.alert";
    private const string Approved = "membership.approved";

    [Fact]
    public async Task Each_member_reads_only_the_types_they_turned_off()
    {
        var (tenant, member, other) = await SeedAsync();
        await using var provider = TenantReaderData.BuildProvider(fx.AppConnectionString);
        await using var scope = provider.CreateAsyncScope();
        var repository = NewRepository(scope.ServiceProvider, tenant);

        await repository.SetMutedAsync(member, Tracker, true);
        await repository.SetMutedAsync(member, Approved, true);
        await repository.SetMutedAsync(other, Approved, true);
        await repository.SetMutedAsync(member, Approved, false);

        (await repository.GetMutedTypesAsync(member)).Should().BeEquivalentTo([Tracker]);
        (await repository.GetMutedTypesAsync(other)).Should().BeEquivalentTo([Approved]);
    }

    [Fact]
    public async Task Turning_a_type_off_twice_keeps_one_row()
    {
        var (tenant, member, _) = await SeedAsync();
        await using var provider = TenantReaderData.BuildProvider(fx.AppConnectionString);
        await using var scope = provider.CreateAsyncScope();
        var repository = NewRepository(scope.ServiceProvider, tenant);

        await repository.SetMutedAsync(member, Tracker, true);
        await repository.SetMutedAsync(member, Tracker, true);

        await using var conn = await fx.OpenMigratorConnectionAsync();
        await conn.PinTenantAsync(tenant);
        (await conn.ScalarAsync<long>(
            "SELECT count(*) FROM notification_bell_mutes WHERE subject_id = @s", ("s", member))).Should().Be(1);
        var again = () => conn.ExecuteAsync(
            "INSERT INTO notification_bell_mutes (id, tenant_id, subject_id, notification_type) VALUES (gen_random_uuid(), @t, @s, @type)",
            ("t", tenant), ("s", member), ("type", Tracker));
        (await again.Should().ThrowAsync<PostgresException>()).Which.SqlState.Should().Be(PostgresErrorCodes.UniqueViolation);
    }

    [Fact]
    public async Task Another_tenant_reads_and_writes_none_of_the_rows()
    {
        var (tenant, member, _) = await SeedAsync();
        var (otherTenant, _, _) = await SeedAsync();
        await using var provider = TenantReaderData.BuildProvider(fx.AppConnectionString);
        await using (var scope = provider.CreateAsyncScope())
            await NewRepository(scope.ServiceProvider, tenant).SetMutedAsync(member, Tracker, true);

        await using (var scope = provider.CreateAsyncScope())
            (await NewRepository(scope.ServiceProvider, otherTenant).GetMutedTypesAsync(member)).Should().BeEmpty();

        await using var conn = await fx.OpenAppConnectionAsync();
        await conn.PinTenantAsync(otherTenant);
        (await conn.ScalarAsync<long>(
            "SELECT count(*) FROM notification_bell_mutes WHERE subject_id = @s", ("s", member))).Should().Be(0);
        (await conn.ExecuteAsync(
            "DELETE FROM notification_bell_mutes WHERE subject_id = @s", ("s", member))).Should().Be(0);
        var planted = () => conn.ExecuteAsync(
            "INSERT INTO notification_bell_mutes (id, tenant_id, subject_id, notification_type) VALUES (gen_random_uuid(), @t, @s, @type)",
            ("t", tenant), ("s", member), ("type", Approved));
        (await planted.Should().ThrowAsync<PostgresException>()).Which.SqlState.Should().Be(PostgresErrorCodes.InsufficientPrivilege);
    }

    [Fact]
    public async Task A_members_rows_go_with_the_member()
    {
        var (tenant, member, _) = await SeedAsync();
        await using var provider = TenantReaderData.BuildProvider(fx.AppConnectionString);
        await using (var scope = provider.CreateAsyncScope())
            await NewRepository(scope.ServiceProvider, tenant).SetMutedAsync(member, Tracker, true);

        await using var conn = await fx.OpenMigratorConnectionAsync();
        await conn.ExecuteAsync("DELETE FROM subjects WHERE id = @s", ("s", member));
        await conn.PinTenantAsync(tenant);
        (await conn.ScalarAsync<long>(
            "SELECT count(*) FROM notification_bell_mutes WHERE subject_id = @s", ("s", member))).Should().Be(0);
    }

    private static NotificationBellMuteRepository NewRepository(IServiceProvider scope, Guid tenant)
    {
        TenantReaderData.Resolve(scope, tenant);
        return new NotificationBellMuteRepository(scope.GetRequiredService<INocturneDbContextFactory>());
    }

    private async Task<(Guid Tenant, Guid Member, Guid Other)> SeedAsync()
    {
        var tenant = Guid.NewGuid();
        var member = Guid.CreateVersion7();
        var other = Guid.CreateVersion7();
        await using var conn = await fx.OpenMigratorConnectionAsync();
        await conn.SeedTenantAsync(tenant, $"bell-{tenant:N}", "bell-mute-test");
        await conn.ExecuteAsync(
            """
            INSERT INTO subjects (id, name, username, is_active, is_system_subject, created_at, updated_at, approval_status)
            VALUES (@member, 'Member', @memberName, true, false, now(), now(), 'Approved'),
                   (@other, 'Other', @otherName, true, false, now(), now(), 'Approved');
            """,
            ("member", member), ("memberName", $"member-{member:N}"), ("other", other), ("otherName", $"other-{other:N}"));
        return (tenant, member, other);
    }
}
