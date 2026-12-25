using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.API.Services.Auth;
using Nocturne.API.Services.Identity;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.API.Tests.Services.Identity;

/// <summary>Writes a team's reason straight to the tables of a <see cref="MigratedDatabase"/>, for a test of what happens beside one.</summary>
internal static class TeamReasonSeeds
{
    private static readonly CancellationToken Ct = CancellationToken.None;

    private static GrantRevocationService Revocation() =>
        new(new GuestSessionCacheService(new MemoryCache(new MemoryCacheOptions())), new MemoryCache(new MemoryCacheOptions()));

    /// <summary>
    /// Gives <paramref name="subject"/> the reason of a new team's access to <paramref name="tenant"/>
    /// giving <paramref name="role"/> until <paramref name="endsAt"/>, with the staff rows it stands on,
    /// adding the row when they hold none, and projects it as the startup check does. A reason of a team
    /// with access to another site (<paramref name="accessTenant"/>) stands on nothing at this one, so it
    /// is written alone and the check, which would remove it, does not run.
    /// </summary>
    public static async Task<Guid> GiveAsync(
        MigratedDatabase database, DateTime now, Guid tenant, Guid subject, Guid role, string teamName, bool limitTo24Hours = false, Guid? accessTenant = null,
        DateTime? endsAt = null)
    {
        var members = new TenantMembershipRepository(
            new SuppliedContextFactory(() => TestContexts.Context(database.AppConnectionString, tenant)), AccountLinkRoutes.Off);
        var existing = (await members.FindMemberAsync(tenant, subject, Ct))?.Id;
        var member = existing ?? Guid.CreateVersion7();
        var team = Guid.CreateVersion7();
        var access = Guid.CreateVersion7();
        var reason = Guid.CreateVersion7();
        var limit = limitTo24Hours ? "true" : "false";
        var ends = endsAt is { } end ? $"'{end:O}'" : "NULL";
        var at = accessTenant ?? tenant;
        var teamMember = Guid.CreateVersion7();
        var staff = accessTenant is null
            ? $"""
                INSERT INTO team_tenant_access_roles (id, team_tenant_access_id, tenant_role_id)
                VALUES ('{Guid.CreateVersion7()}', '{access}', '{role}');
                INSERT INTO team_members (id, team_id, subject_id, kind, limit_to_24_hours, ends_at)
                VALUES ('{teamMember}', '{team}', '{subject}', 'staff', false, {ends});
                INSERT INTO team_site_staff (id, team_tenant_access_id, team_member_id, status)
                VALUES ('{Guid.CreateVersion7()}', '{access}', '{teamMember}', 'approved');
                """
            : string.Empty;
        await using var seed = await NpgsqlTestCommands.OpenAsync(database.MigratorConnectionString);
        await seed.PinTenantAsync(at);
        await seed.ExecuteAsync($"""
            INSERT INTO teams (id, name) VALUES ('{team}', '{teamName}');
            INSERT INTO team_tenant_access (id, team_id, tenant_id, limit_to_24_hours)
            VALUES ('{access}', '{team}', '{at}', {limit});
            {staff}
            """);
        await seed.PinTenantAsync(tenant);
        await seed.ExecuteAsync($"""
            {(existing is null ? $"""
                INSERT INTO tenant_members (id, tenant_id, subject_id, limit_to_24_hours, sys_created_at, sys_updated_at)
                VALUES ('{member}', '{tenant}', '{subject}', {limit}, now(), now());
                """ : "")}
            INSERT INTO tenant_member_reasons (id, tenant_member_id, kind, source_id, limit_to_24_hours, access_ends_at)
            VALUES ('{reason}', '{member}', 'team', '{access}', {limit}, {ends});
            INSERT INTO tenant_member_reason_roles (id, tenant_member_reason_id, tenant_role_id)
            VALUES ('{Guid.CreateVersion7()}', '{reason}', '{role}');
            """);
        if (accessTenant is null)
            await ReconcileAsync(database, now);
        return team;
    }

    /// <summary>Brings every membership into line with its reasons and its team's rows, as the startup check does.</summary>
    public static Task ReconcileAsync(MigratedDatabase database, DateTime now) =>
        DatabaseInitializationExtensions.ReconcileMembershipReasonsAsync(
            database.MigratorConnectionString, now,
            (unit, changes, ct) => TeamReasonWrites.ApplyAsync(unit, changes, Revocation(), now, ct),
            NullLogger.Instance, Ct);
}
