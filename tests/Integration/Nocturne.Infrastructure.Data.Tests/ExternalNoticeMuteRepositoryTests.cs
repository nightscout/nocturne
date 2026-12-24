using Microsoft.Extensions.DependencyInjection;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Infrastructure.Data.Tests.Rls;
using Nocturne.Tests.Shared.Infrastructure;
using Npgsql;

namespace Nocturne.Infrastructure.Data.Tests;

/// <summary>
/// The senders members muted, against real Postgres under the runtime role: each member reads
/// only their own, another tenant reads none, and the table holds one row per member and sender.
/// </summary>
[Trait("Category", "Integration")]
[Collection("RLS completeness")]
public class ExternalNoticeMuteRepositoryTests(RlsCompletenessFixture fx)
{
    private const string FirstApp = "client-1";
    private const string SecondApp = "client-2";

    [Fact]
    public async Task Each_member_reads_only_the_senders_they_muted()
    {
        var (tenant, member, other) = await SeedAsync();
        await using var provider = TenantReaderData.BuildProvider(fx.AppConnectionString);
        await using var scope = provider.CreateAsyncScope();
        var repository = NewRepository(scope.ServiceProvider, tenant);

        await repository.SetMutedAsync(member, "app", FirstApp, true);
        await repository.SetMutedAsync(member, "app", SecondApp, true);
        await repository.SetMutedAsync(other, "app", SecondApp, true);
        await repository.SetMutedAsync(member, "app", SecondApp, false);

        (await repository.GetMutedSendersAsync(member)).Should().BeEquivalentTo([("app", FirstApp)]);
        (await repository.GetMutedSendersAsync(other)).Should().BeEquivalentTo([("app", SecondApp)]);
    }

    [Fact]
    public async Task A_send_finds_the_members_of_its_own_tenant_who_muted_that_sender()
    {
        var (tenant, member, other) = await SeedAsync();
        var (otherTenant, stranger, _) = await SeedAsync();
        await using var provider = TenantReaderData.BuildProvider(fx.AppConnectionString);
        await using (var scope = provider.CreateAsyncScope())
            await NewRepository(scope.ServiceProvider, otherTenant).SetMutedAsync(stranger, "app", FirstApp, true);
        await using var own = provider.CreateAsyncScope();
        var repository = NewRepository(own.ServiceProvider, tenant);
        await repository.SetMutedAsync(member, "app", FirstApp, true);
        await repository.SetMutedAsync(other, "app", SecondApp, true);

        (await repository.GetMembersWhoMutedAsync("app", FirstApp)).Should().Equal(member);
        (await repository.GetMembersWhoMutedAsync("operator", FirstApp)).Should().BeEmpty();
    }

    [Fact]
    public async Task Muting_a_sender_twice_keeps_one_row()
    {
        var (tenant, member, _) = await SeedAsync();
        await using var provider = TenantReaderData.BuildProvider(fx.AppConnectionString);
        await using var scope = provider.CreateAsyncScope();
        var repository = NewRepository(scope.ServiceProvider, tenant);

        await repository.SetMutedAsync(member, "app", FirstApp, true);
        await repository.SetMutedAsync(member, "app", FirstApp, true);

        await using var conn = await fx.OpenMigratorConnectionAsync();
        await conn.PinTenantAsync(tenant);
        (await conn.ScalarAsync<long>(
            "SELECT count(*) FROM external_notice_mutes WHERE subject_id = @s", ("s", member))).Should().Be(1);
        var again = () => conn.ExecuteAsync(
            "INSERT INTO external_notice_mutes (id, tenant_id, subject_id, sender_kind, sender_id) VALUES (gen_random_uuid(), @t, @s, 'app', @type)",
            ("t", tenant), ("s", member), ("type", FirstApp));
        (await again.Should().ThrowAsync<PostgresException>()).Which.SqlState.Should().Be(PostgresErrorCodes.UniqueViolation);
    }

    [Fact]
    public async Task Another_tenant_reads_and_writes_none_of_the_rows()
    {
        var (tenant, member, _) = await SeedAsync();
        var (otherTenant, _, _) = await SeedAsync();
        await using var provider = TenantReaderData.BuildProvider(fx.AppConnectionString);
        await using (var scope = provider.CreateAsyncScope())
            await NewRepository(scope.ServiceProvider, tenant).SetMutedAsync(member, "app", FirstApp, true);

        await using (var scope = provider.CreateAsyncScope())
            (await NewRepository(scope.ServiceProvider, otherTenant).GetMutedSendersAsync(member)).Should().BeEmpty();

        await using var conn = await fx.OpenAppConnectionAsync();
        await conn.PinTenantAsync(otherTenant);
        (await conn.ScalarAsync<long>(
            "SELECT count(*) FROM external_notice_mutes WHERE subject_id = @s", ("s", member))).Should().Be(0);
        (await conn.ExecuteAsync(
            "DELETE FROM external_notice_mutes WHERE subject_id = @s", ("s", member))).Should().Be(0);
        var planted = () => conn.ExecuteAsync(
            "INSERT INTO external_notice_mutes (id, tenant_id, subject_id, sender_kind, sender_id) VALUES (gen_random_uuid(), @t, @s, 'app', @type)",
            ("t", tenant), ("s", member), ("type", SecondApp));
        (await planted.Should().ThrowAsync<PostgresException>()).Which.SqlState.Should().Be(PostgresErrorCodes.InsufficientPrivilege);
    }

    [Fact]
    public async Task A_members_rows_go_with_the_member()
    {
        var (tenant, member, _) = await SeedAsync();
        await using var provider = TenantReaderData.BuildProvider(fx.AppConnectionString);
        await using (var scope = provider.CreateAsyncScope())
            await NewRepository(scope.ServiceProvider, tenant).SetMutedAsync(member, "app", FirstApp, true);

        await using var conn = await fx.OpenMigratorConnectionAsync();
        await conn.ExecuteAsync("DELETE FROM subjects WHERE id = @s", ("s", member));
        await conn.PinTenantAsync(tenant);
        (await conn.ScalarAsync<long>(
            "SELECT count(*) FROM external_notice_mutes WHERE subject_id = @s", ("s", member))).Should().Be(0);
    }

    private static ExternalNoticeMuteRepository NewRepository(IServiceProvider scope, Guid tenant)
    {
        TenantReaderData.Resolve(scope, tenant);
        return new ExternalNoticeMuteRepository(scope.GetRequiredService<INocturneDbContextFactory>());
    }

    private async Task<(Guid Tenant, Guid Member, Guid Other)> SeedAsync()
    {
        var tenant = Guid.NewGuid();
        var member = Guid.CreateVersion7();
        var other = Guid.CreateVersion7();
        await using var conn = await fx.OpenMigratorConnectionAsync();
        await conn.SeedTenantAsync(tenant, $"mute-{tenant:N}", "sender-mute-test");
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
