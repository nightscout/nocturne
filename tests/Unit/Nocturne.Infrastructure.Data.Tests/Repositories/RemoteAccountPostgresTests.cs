using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Nocturne.Core.Contracts.Auth;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.Identity;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Tests.Shared.Infrastructure;
using Npgsql;
using Xunit;

namespace Nocturne.Infrastructure.Data.Tests.Repositories;

/// <summary>
/// A remote account (<see cref="SubjectKind.Remote"/>) on PostgreSQL under the runtime role: the one
/// writer makes one account per person of a server, the account holds no standing here whatever its
/// rows say, and the one writer of memberships gives it data permissions only.
/// </summary>
[Trait("Category", "Integration")]
public class RemoteAccountPostgresTests(RemoteAccountPostgresTests.Database database)
    : IClassFixture<RemoteAccountPostgresTests.Database>
{
    private static readonly CancellationToken Ct = CancellationToken.None;
    private static readonly DateTime Now = new(2026, 12, 2, 12, 0, 0, DateTimeKind.Utc);

    public sealed class Database() : MigratedDatabase("remote_accounts");

    private NocturneDbContext Context(Guid tenant) => TestContexts.Context(database.AppConnectionString, tenant);

    private RemoteAccountRepository Accounts() => new(new SuppliedContextFactory(() => Context(Guid.Empty)));

    private sealed record Site(
        Guid Tenant, SuppliedContextFactory Factory, TenantMembershipRepository Members, Guid Owner, Guid OwnerRole,
        Guid AdminRole, Guid CaretakerRole, Guid ViewerRole);

    private async Task<Guid> SeedPeerAsync(string host)
    {
        var peer = Guid.CreateVersion7();
        await using var conn = await NpgsqlTestCommands.OpenAsync(database.MigratorConnectionString);
        await conn.ExecuteAsync(
            "INSERT INTO peers (id, address, first_linked_at, protocol_versions) VALUES (@id, @address, now(), ARRAY[1]);",
            ("id", peer), ("address", $"https://{host}-{peer:N}.example"));
        return peer;
    }

    private async Task<Site> SeedSiteAsync(string slug)
    {
        var tenant = Guid.NewGuid();
        await NpgsqlTestCommands.SeedTenantAsync(database.MigratorConnectionString, tenant, $"{slug}-{tenant:N}", "remote-accounts");
        var factory = new SuppliedContextFactory(() => Context(tenant));
        var members = new TenantMembershipRepository(factory, AccountLinkRoutes.Off);
        var owner = await new SubjectRepository(factory, AccountLinkRoutes.Off).CreateAsync(new NewSubject($"{slug}-owner"), Ct);
        await new PasskeyCredentialRepository(factory).CreateAsync(
            new NewPasskeyCredential(owner, Guid.NewGuid().ToByteArray(), [1], 0, [], null, null, Now), Ct);
        await members.SeedRolesAsync(tenant, Ct);
        async Task<Guid> Role(string roleSlug) => (await members.FindRoleIdBySlugAsync(tenant, roleSlug, Ct))!.Value;
        var site = new Site(
            tenant, factory, members, owner, await Role(RoleSeeds.Owner), await Role(RoleSeeds.Admin),
            await Role(RoleSeeds.Caretaker), await Role(RoleSeeds.Viewer));
        (await members.AddMemberAsync(Member(site, owner, [site.OwnerRole]), Ct)).Should().BeTrue();
        return site;
    }

    private static NewTenantMember Member(
        Site site, Guid subject, IReadOnlyList<Guid> roles, IReadOnlyList<string>? permissions = null) =>
        new(site.Tenant, subject, roles, permissions) { How = MembershipJoinHow.Direct, By = null };

    /// <summary>A membership row and role link written past the writer, as a hand edit of the database would.</summary>
    private async Task ForceMembershipAsync(Site site, Guid subject, Guid role, string permissionsJson)
    {
        var member = Guid.CreateVersion7();
        await NpgsqlTestCommands.ExecuteAsTenantAsync(
            database.MigratorConnectionString, site.Tenant,
            $"""
            INSERT INTO tenant_members (id, tenant_id, subject_id, direct_permissions, sys_created_at, sys_updated_at, limit_to_24_hours)
            VALUES ('{member}', '{site.Tenant}', '{subject}', '{permissionsJson}'::jsonb, now(), now(), false);
            INSERT INTO tenant_member_roles (id, tenant_member_id, tenant_role_id, sys_created_at)
            VALUES ('{Guid.CreateVersion7()}', '{member}', '{role}', now());
            """);
    }

    [Fact]
    public async Task ThePersonOfAPeer_HasOneAccount_FoundByPeerAndIdAlone()
    {
        var accounts = Accounts();
        var peer = await SeedPeerAsync("clinic");
        var otherPeer = await SeedPeerAsync("other");
        var remoteId = Guid.CreateVersion7();

        (await accounts.FindAsync(peer, remoteId, Ct)).Should().BeNull();
        var account = await accounts.FindOrCreateAsync(peer, remoteId, "  Dr Sam Okafor ", Ct);

        (await accounts.FindOrCreateAsync(peer, remoteId, "A Different Name", Ct)).Should().Be(account);
        (await accounts.FindAsync(peer, remoteId, Ct)).Should().Be(account);
        (await accounts.FindAsync(otherPeer, remoteId, Ct)).Should().BeNull("the same id on another server is another person");
        var elsewhere = await accounts.FindOrCreateAsync(otherPeer, remoteId, "Dr Sam Okafor", Ct);
        elsewhere.Should().NotBe(account);

        await using var db = Context(Guid.Empty);
        var stored = await db.Subjects.AsNoTracking().SingleAsync(s => s.Id == account);
        stored.Kind.Should().Be(SubjectKind.Remote);
        stored.Name.Should().Be("Dr Sam Okafor", "an account keeps the name it was made under");
        stored.Should().BeEquivalentTo(
            new { IsActive = true, IsSystemSubject = false, IsDemoSubject = false, IsPlatformAdmin = false, Username = (string?)null, Email = (string?)null });
        var homes = await accounts.GetHomesAsync([account, elsewhere, Guid.CreateVersion7()], Ct);
        homes.Keys.Should().BeEquivalentTo([account, elsewhere]);
        homes[account].Should().BeEquivalentTo(new { PeerId = peer, RemoteSubjectId = remoteId });
        homes[account].HomeServer.Should().StartWith("https://clinic-");
    }

    [Fact]
    public async Task ManyRequestsForOnePerson_MakeOneAccount()
    {
        var peer = await SeedPeerAsync("racing");
        var remoteId = Guid.CreateVersion7();

        var made = await Task.WhenAll(Enumerable.Range(0, 8)
            .Select(_ => Task.Run(() => Accounts().FindOrCreateAsync(peer, remoteId, "Racing", Ct))));

        made.Distinct().Should().ContainSingle();
        await using var db = Context(Guid.Empty);
        (await db.RemoteAccounts.CountAsync(a => a.PeerId == peer)).Should().Be(1);
        (await db.Subjects.CountAsync(s => s.Name == "Racing" && s.Kind == SubjectKind.Remote)).Should().Be(1);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public async Task AnAccount_NeedsAName(string name)
    {
        var peer = await SeedPeerAsync("nameless");

        await FluentActions.Awaiting(() => Accounts().FindOrCreateAsync(peer, Guid.CreateVersion7(), name, Ct))
            .Should().ThrowAsync<ArgumentException>();
        await FluentActions.Awaiting(() => Accounts().FindOrCreateAsync(peer, Guid.CreateVersion7(), new string('n', 256), Ct))
            .Should().ThrowAsync<ArgumentException>();
    }

    /// <summary>
    /// The kind on the subject's row decides whether an account is remote. A home row attached to an
    /// account of this server names no one.
    /// </summary>
    [Fact]
    public async Task AHomeRowOnALocalAccount_NamesNoRemoteAccount()
    {
        var site = await SeedSiteAsync("homerow");
        var peer = await SeedPeerAsync("forged");
        var remoteId = Guid.CreateVersion7();
        await using (var conn = await NpgsqlTestCommands.OpenAsync(database.MigratorConnectionString))
        {
            await conn.ExecuteAsync(
                "INSERT INTO remote_accounts (subject_id, peer_id, remote_subject_id) VALUES (@subject, @peer, @remote);",
                ("subject", site.Owner), ("peer", peer), ("remote", remoteId));
        }

        (await Accounts().FindAsync(peer, remoteId, Ct)).Should().BeNull();
        (await Accounts().GetHomesAsync([site.Owner], Ct)).Should().BeEmpty();
    }

    /// <summary>
    /// A remote account has no credential and has never signed in here, which is what an unclaimed
    /// account looks like; the cleanup that deletes those must still never take one.
    /// </summary>
    [Fact]
    public async Task ARemoteAccount_IsNeverUnclaimed()
    {
        var remote = await Accounts().FindOrCreateAsync(await SeedPeerAsync("unclaimed"), Guid.CreateVersion7(), "Remote", Ct);
        var local = await new SubjectRepository(new SuppliedContextFactory(() => Context(Guid.Empty)), AccountLinkRoutes.Off)
            .CreateAsync(new NewSubject("Unclaimed local"), Ct);

        await using var db = Context(Guid.Empty);
        var unclaimed = await SubjectRepository.Unclaimed(db, identityId: null, ownerOf: null)
            .Where(s => s.Id == remote || s.Id == local)
            .Select(s => s.Id)
            .ToListAsync(Ct);

        unclaimed.Should().Equal([local]);
    }

    [Fact]
    public void ARemoteAccount_StoresNoAddress()
    {
        var account = SubjectEntity.NewRemote(Guid.CreateVersion7(), "Remote");

        account.SetEmail("remote@example.test").Should().BeFalse();

        account.Email.Should().BeNull();
        account.ConfirmEmail("remote@example.test", Now).Should().BeFalse();
        account.EmailConfirmedAt.Should().BeNull();
    }

    /// <summary>
    /// A remote member holds no passkey, identity or address by design. It is not locked out, cannot
    /// sign in here, and a site whose only other member it is has not lost its administrators.
    /// </summary>
    [Fact]
    public async Task ARemoteMember_IsNeitherLockedOutNorAbleToSignIn()
    {
        var site = await SeedSiteAsync("standing");
        var remote = await Accounts().FindOrCreateAsync(await SeedPeerAsync("standing"), Guid.CreateVersion7(), "Follower", Ct);
        var locked = await new SubjectRepository(site.Factory, AccountLinkRoutes.Off).CreateAsync(new NewSubject("locked-out"), Ct);
        (await site.Members.AddMemberAsync(Member(site, remote, [site.CaretakerRole]), Ct)).Should().BeTrue();
        (await site.Members.AddMemberAsync(Member(site, locked, [site.ViewerRole]), Ct)).Should().BeTrue();

        (await site.Members.ListOrphanedMembersAsync(site.Tenant, Ct)).Select(m => m.SubjectId)
            .Should().Equal([locked], "only the account of this server with no way in is locked out");
        await using var db = Context(site.Tenant);
        var ids = new[] { site.Owner, remote, locked };
        (await db.Subjects.Where(s => ids.Contains(s.Id)).WhoCanSignIn(db, AccountLinkRoutes.Off).Select(s => s.Id).ToListAsync())
            .Should().Equal([site.Owner]);
        (await db.Subjects.Where(s => ids.Contains(s.Id)).WhoCannotSignIn(db, AccountLinkRoutes.Off).Select(s => s.Id).ToListAsync())
            .Should().Equal([locked]);
        var remoteRow = await db.Subjects.AsNoTracking().SingleAsync(s => s.Id == remote);
        OrphanedSubjectFilter.IsStanding(remoteRow).Should().BeFalse();
        (await site.Members.ListPeopleAsync(site.Tenant, Ct)).Select(m => m.SubjectId)
            .Should().Contain(remote, "a person from another server is still one of the site's people");
    }

    [Fact]
    public async Task ARemoteMember_IsListedWithItsHomeServer()
    {
        var site = await SeedSiteAsync("listed");
        var remote = await Accounts().FindOrCreateAsync(await SeedPeerAsync("listed"), Guid.CreateVersion7(), "Follower", Ct);
        (await site.Members.AddMemberAsync(Member(site, remote, [site.ViewerRole]), Ct)).Should().BeTrue();

        var people = await site.Members.ListPeopleAsync(site.Tenant, Ct);

        var listed = people.Single(m => m.SubjectId == remote);
        listed.SubjectKind.Should().Be(SubjectKind.Remote);
        listed.HomeServer.Should().StartWith("https://listed-");
        people.Single(m => m.SubjectId == site.Owner).Should().BeEquivalentTo(
            new { SubjectKind = SubjectKind.Local, HomeServer = (string?)null });
        (await site.Members.FindMemberAsync(site.Tenant, remote, Ct))!.HomeServer.Should().Be(listed.HomeServer);
    }

    /// <summary>
    /// A membership row that gives a remote account the owner role, written past the writer, is read
    /// as no owner, no administrator and no platform admin.
    /// </summary>
    [Fact]
    public async Task ARowThatGivesARemoteAccountTheOwnerRole_IsReadAsNoOwner()
    {
        var site = await SeedSiteAsync("forcedowner");
        var remote = await Accounts().FindOrCreateAsync(await SeedPeerAsync("forcedowner"), Guid.CreateVersion7(), "Follower", Ct);
        await ForceMembershipAsync(site, remote, site.OwnerRole, """["*"]""");
        await using (var conn = await NpgsqlTestCommands.OpenAsync(database.MigratorConnectionString))
            await conn.ExecuteAsync("UPDATE subjects SET is_platform_admin = true WHERE id = @id;", ("id", remote));

        (await site.Members.ListOwnersAsync(site.Tenant, Ct)).Select(m => m.SubjectId).Should().Equal([site.Owner]);
        (await site.Members.GetOwnerSubjectIdsAsync(site.Tenant, Ct)).Should().Equal([site.Owner]);
        (await site.Members.GetOwnerSubjectIdsWhoCanSignInAsync(site.Tenant, Ct)).Should().Equal([site.Owner]);
        (await site.Members.FindMemberAsync(site.Tenant, remote, Ct))!.IsOwner.Should().BeFalse();
        var read = await site.Members.ReadSubjectMembershipAsync(remote, site.Tenant, Now, Ct);
        read!.Kind.Should().Be(SubjectKind.Remote);
        read.IsPlatformAdmin.Should().BeFalse();
        var subjects = new SubjectRepository(site.Factory, AccountLinkRoutes.Off);
        (await subjects.IsPlatformAdminAsync(remote, Ct)).Should().BeFalse();
        (await subjects.GetSignInStateAsync(remote, Ct)).Should().BeEquivalentTo(
            new SubjectSignInState(IsActive: true, IsPlatformAdmin: true, SubjectKind.Remote),
            "the stored flag is read as it is and carries nothing").And.Match<SubjectSignInState>(s => !s.IsActivePlatformAdmin);
        (await site.Members.ListPlatformAdminsAsync(Ct)).Memberships.Select(a => a.SubjectId).Should().NotContain(remote);
        await using var db = Context(site.Tenant);
        (await db.IsLastOwnerAsync(site.Tenant, (await site.Members.FindMemberAsync(site.Tenant, site.Owner, Ct))!.Id, AccountLinkRoutes.Off, Ct))
            .Should().BeTrue("the remote account's owner row leaves the real owner the last one");
    }

    [Fact]
    public async Task AMembershipWrite_GivesARemoteAccountDataPermissionsOnly()
    {
        var site = await SeedSiteAsync("writes");
        var remote = await Accounts().FindOrCreateAsync(await SeedPeerAsync("writes"), Guid.CreateVersion7(), "Follower", Ct);

        await Refused(() => site.Members.AddMemberAsync(Member(site, remote, [site.OwnerRole]), Ct));
        await Refused(() => site.Members.AddMemberAsync(Member(site, remote, [site.AdminRole]), Ct));
        await Refused(() => site.Members.AddMemberAsync(Member(site, remote, [site.ViewerRole], [Scope.MembersManage]), Ct));
        await Refused(() => site.Members.AddMemberAsync(Member(site, remote, [], [Scope.FullAccess]), Ct));
        await Refused(() => site.Members.AddDirectMemberAsync(Member(site, remote, [site.OwnerRole]), Now, Ct));
        (await site.Members.FindMemberAsync(site.Tenant, remote, Ct)).Should().BeNull("a refused write leaves nothing behind");

        (await site.Members.AddMemberAsync(
            Member(site, remote, [site.CaretakerRole], [Scope.GoalsWrite, Scope.ConnectorsReadWrite]), Ct)).Should().BeTrue();
        var member = (await site.Members.FindMemberAsync(site.Tenant, remote, Ct))!.Id;

        await Refused(() => site.Members.SetDirectPermissionsAsync(site.Tenant, member, [Scope.TenantSettings], Now, Ct));
        await Refused(() => site.Members.SetDirectPermissionsAsync(site.Tenant, member, [Scope.AuditRead], Now, Ct));
        await Refused(() => InUnitAsync(site, members => members.ReplaceRolesUnlessLastOwnerAsync(
            site.Tenant, member, [site.CaretakerRole], [site.OwnerRole], Now, Ct)));
        await Refused(() => InUnitAsync(site, members => members.ReplaceRolesUnlessLastOwnerAsync(
            site.Tenant, member, [], [site.AdminRole], Now, Ct)));

        (await site.Members.SetDirectPermissionsAsync(site.Tenant, member, [Scope.TreatmentsReadWrite], Now, Ct)).Should().BeTrue();
        (await InUnitAsync(site, members => members.ReplaceRolesUnlessLastOwnerAsync(
            site.Tenant, member, [site.CaretakerRole], [site.ViewerRole], Now, Ct))).Should().Be(OwnerGuardedChange.Changed);
        var kept = (await site.Members.FindMemberAsync(site.Tenant, remote, Ct))!;
        kept.Roles.Select(r => r.Slug).Should().Equal([RoleSeeds.Viewer]);
        kept.DirectPermissions.Should().Equal([Scope.TreatmentsReadWrite]);
    }

    /// <summary>The same writes are an account holder's to be given.</summary>
    [Fact]
    public async Task AMembershipWrite_GivesALocalAccountWhatItIsAsked()
    {
        var site = await SeedSiteAsync("localwrites");
        var local = await new SubjectRepository(site.Factory, AccountLinkRoutes.Off).CreateAsync(new NewSubject("local"), Ct);

        (await site.Members.AddMemberAsync(Member(site, local, [site.AdminRole], [Scope.MembersManage]), Ct)).Should().BeTrue();

        (await site.Members.FindMemberAsync(site.Tenant, local, Ct))!.Holds(Scope.MembersManage).Should().BeTrue();
    }

    /// <summary>Taking access away is never refused, even from a row that holds what it may not.</summary>
    [Fact]
    public async Task ARemoteAccountsMembership_CanAlwaysBeNarrowedAndRemoved()
    {
        var site = await SeedSiteAsync("narrow");
        var remote = await Accounts().FindOrCreateAsync(await SeedPeerAsync("narrow"), Guid.CreateVersion7(), "Follower", Ct);
        await ForceMembershipAsync(site, remote, site.AdminRole, """["members.manage"]""");
        var member = (await site.Members.FindMemberAsync(site.Tenant, remote, Ct))!.Id;

        (await site.Members.SetDirectPermissionsAsync(site.Tenant, member, null, Now, Ct)).Should().BeTrue();
        (await InUnitAsync(site, members => members.ReplaceRolesUnlessLastOwnerAsync(
            site.Tenant, member, [site.AdminRole], [], Now, Ct))).Should().Be(OwnerGuardedChange.Changed);

        var narrowed = (await site.Members.FindMemberAsync(site.Tenant, remote, Ct))!;
        narrowed.Roles.Should().BeEmpty();
        narrowed.DirectPermissions.Should().BeNull();
    }

    private static async Task Refused(Func<Task> write) =>
        (await FluentActions.Awaiting(write).Should().ThrowAsync<RemoteAccountAccessException>())
            .Which.Message.Should().Be(RemoteAccountAccessException.Detail);

    private static async Task<T> InUnitAsync<T>(Site site, Func<TenantMembershipRepository, Task<T>> work)
    {
        await using var unit = DbUnitOfWork.Own(await site.Factory.CreateForTenantAsync(site.Tenant, Ct));
        var result = default(T)!;
        await unit.CommitAsync(async token =>
        {
            result = await work(new TenantMembershipRepository(unit, AccountLinkRoutes.Off));
            await unit.Context.SaveChangesAsync(token);
        }, ct: Ct);
        return result;
    }
}
