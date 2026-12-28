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
        var owner = await new SubjectRepository(factory, AccountLinkRoutes.Off, time: TimeProvider.System).CreateAsync(new NewSubject($"{slug}-owner"), Ct);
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
        (await FluentActions.Awaiting(() => Accounts().FindOrCreateAsync(peer, remoteId, "Follower", Ct))
                .Should().ThrowAsync<RemoteAccountConflictException>())
            .Which.Should().BeEquivalentTo(new { PeerId = peer, RemoteSubjectId = remoteId, HeldBy = site.Owner });
    }

    /// <summary>
    /// A remote account has no credential and has never signed in here, which is what an unclaimed
    /// account looks like; the cleanup that deletes those must still never take one.
    /// </summary>
    [Fact]
    public async Task ARemoteAccount_IsNeverUnclaimed()
    {
        var remote = await Accounts().FindOrCreateAsync(await SeedPeerAsync("unclaimed"), Guid.CreateVersion7(), "Remote", Ct);
        var local = await new SubjectRepository(new SuppliedContextFactory(() => Context(Guid.Empty)), AccountLinkRoutes.Off, time: TimeProvider.System)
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
        var locked = await new SubjectRepository(site.Factory, AccountLinkRoutes.Off, time: TimeProvider.System).CreateAsync(new NewSubject("locked-out"), Ct);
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
        var subjects = new SubjectRepository(site.Factory, AccountLinkRoutes.Off, time: TimeProvider.System);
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
        var local = await new SubjectRepository(site.Factory, AccountLinkRoutes.Off, time: TimeProvider.System).CreateAsync(new NewSubject("local"), Ct);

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

    /// <summary>The SQL rule for an account of this server is the loaded one, for every kind.</summary>
    [Fact]
    public async Task AnAccountOfThisServer_IsTheSameInSqlAsLoaded()
    {
        var site = await SeedSiteAsync("sqlkind");
        var remote = await Accounts().FindOrCreateAsync(await SeedPeerAsync("sqlkind"), Guid.CreateVersion7(), "Follower", Ct);
        await using var db = Context(site.Tenant);

        var both = db.Subjects.AsNoTracking().Where(s => s.Id == site.Owner || s.Id == remote);

        var loaded = await both.Select(s => new { s.Id, s.Kind }).ToListAsync(Ct);
        var inSql = await both.Where(s => AccountOfThisServer.Is(s.Kind)).Select(s => s.Id).ToListAsync(Ct);

        loaded.Select(s => s.Kind).Should().BeEquivalentTo(Enum.GetValues<SubjectKind>());
        inSql.Should().BeEquivalentTo(loaded.Where(s => AccountOfThisServer.Is(s.Kind)).Select(s => s.Id));
        (await both.OfThisServer().Select(s => s.Id).ToListAsync(Ct)).Should().BeEquivalentTo(inSql);
    }

    /// <summary>The SQL owner rule is the loaded one, for each kind of account with and without the owner role.</summary>
    [Fact]
    public async Task TheOwnerRule_IsTheSameInSqlAsLoaded()
    {
        var site = await SeedSiteAsync("sqlowner");
        var peer = await SeedPeerAsync("sqlowner");
        var subjects = new SubjectRepository(site.Factory, AccountLinkRoutes.Off, time: TimeProvider.System);
        var localViewer = await subjects.CreateAsync(new NewSubject("local-viewer"), Ct);
        (await site.Members.AddMemberAsync(Member(site, localViewer, [site.ViewerRole]), Ct)).Should().BeTrue();
        var remoteOwner = await Accounts().FindOrCreateAsync(peer, Guid.CreateVersion7(), "Owning Follower", Ct);
        await ForceMembershipAsync(site, remoteOwner, site.OwnerRole, "[]");
        var remoteViewer = await Accounts().FindOrCreateAsync(peer, Guid.CreateVersion7(), "Viewing Follower", Ct);
        await ForceMembershipAsync(site, remoteViewer, site.ViewerRole, "[]");
        await using var db = Context(site.Tenant);

        var owning = await db.TenantMembers.AsNoTracking().Where(m => m.TenantId == site.Tenant).Owning()
            .Select(m => m.SubjectId).ToListAsync(Ct);
        var loaded = await site.Members.ListMembersAsync(site.Tenant, Ct);

        loaded.Select(m => (m.SubjectKind, IsOwner: m.Roles.Any(r => r.Slug == RoleSeeds.Owner))).Should().BeEquivalentTo(
            [(SubjectKind.Local, true), (SubjectKind.Local, false), (SubjectKind.Remote, true), (SubjectKind.Remote, false)],
            "every combination is read");
        loaded.Where(m => m.IsOwner).Select(m => m.SubjectId).Should().BeEquivalentTo(owning).And.Equal([site.Owner]);
    }

    /// <summary>
    /// A row that holds more than it may, read anywhere a membership's permissions are read, counts as
    /// data permissions only.
    /// </summary>
    [Fact]
    public async Task ARowThatRunsTheSite_CountsAsDataPermissionsForARemoteAccount()
    {
        var site = await SeedSiteAsync("counted");
        var remote = await Accounts().FindOrCreateAsync(await SeedPeerAsync("counted"), Guid.CreateVersion7(), "Follower", Ct);
        await ForceMembershipAsync(site, remote, site.AdminRole, """["*"]""");

        var member = (await site.Members.FindMemberAsync(site.Tenant, remote, Ct))!;
        var access = (await site.Members.GetMemberAccessAsync(site.Tenant, remote, Now, Ct))!;
        var facts = (await site.Members.ReadSubjectMembershipAsync(remote, site.Tenant, Now, Ct))!.Membership!;

        member.Holds(Scope.MembersManage).Should().BeFalse();
        member.Holds(Scope.GlucoseRead).Should().BeTrue();
        foreach (var permissions in new[] { member.EffectivePermissions().ToList(), [.. access.EffectivePermissions], [.. facts.Access.EffectivePermissions], [.. facts.Direct!.EffectivePermissions] })
        {
            permissions.Should().NotIntersectWith(Scope.AdministrativePermissions).And.NotContain(Scope.FullAccess);
            permissions.Should().Contain(Scope.GlucoseRead);
        }
    }

    [Fact]
    public async Task ARoleARemoteAccountHolds_MayNotBeMadeToRunTheSite()
    {
        var site = await SeedSiteAsync("roleedit");
        var remote = await Accounts().FindOrCreateAsync(await SeedPeerAsync("roleedit"), Guid.CreateVersion7(), "Follower", Ct);
        var readers = await site.Members.CreateRoleAsync(
            new NewTenantRole(site.Tenant, "Readers", "readers", null, [Scope.GlucoseRead], IsSystem: false), Ct);
        (await site.Members.AddMemberAsync(Member(site, remote, [readers.Id]), Ct)).Should().BeTrue();

        await Refused(() => TeamWrites.EditRoleAsync(
            site.Factory, site.Tenant, readers.Id,
            new TenantRoleEdit("Readers", "readers", null, [Scope.GlucoseRead, Scope.MembersManage, Scope.TenantSettings]), site.Owner, Now));
        await Refused(() => TeamWrites.EditRoleAsync(
            site.Factory, site.Tenant, readers.Id, new TenantRoleEdit("Readers", "readers", null, [Scope.FullAccess]), site.Owner, Now));

        (await site.Members.GetRoleAsync(site.Tenant, readers.Id, Ct))!.Permissions.Should().Equal([Scope.GlucoseRead]);
        (await TeamWrites.EditRoleAsync(
                site.Factory, site.Tenant, readers.Id,
                new TenantRoleEdit("Readers", "readers", null, [Scope.GlucoseRead, Scope.TreatmentsRead]), site.Owner, Now))
            .Outcome.Should().Be(RoleChangeOutcome.Changed, "a data-only edit gives the remote account nothing that runs the site");
    }

    private static readonly TenantRoleEdit RunsTheSite = new("Readers", "readers", null, [Scope.GlucoseRead, Scope.MembersManage]);

    private async Task<(Site Site, Guid Remote, Guid Readers)> SeedRoleRaceAsync(string slug)
    {
        var site = await SeedSiteAsync(slug);
        var remote = await Accounts().FindOrCreateAsync(await SeedPeerAsync(slug), Guid.CreateVersion7(), "Follower", Ct);
        var readers = await site.Members.CreateRoleAsync(
            new NewTenantRole(site.Tenant, "Readers", "readers", null, [Scope.GlucoseRead], IsSystem: false), Ct);
        return (site, remote, readers.Id);
    }

    /// <summary>
    /// Runs <paramref name="work"/> in a unit of its own, saves what it staged, and holds the transaction open until
    /// <paramref name="release"/> completes. <c>Held</c> is the unit's backend once the work has run.
    /// </summary>
    private static (Task<int> Held, Task Done) HoldOpen(Site site, Func<DbUnitOfWork, CancellationToken, Task> work, Task release)
    {
        var held = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var done = Task.Run(async () =>
        {
            await using var unit = await DbUnitOfWork.OpenForTenantAsync(site.Factory, site.Tenant);
            await unit.CommitAsync(async ct =>
            {
                await work(unit, ct);
                await unit.Context.SaveChangesAsync(ct);
                held.TrySetResult(((NpgsqlConnection)unit.Context.Database.GetDbConnection()).ProcessID);
                await release;
            }, Ct);
        });
        _ = done.ContinueWith(
            t => held.TrySetException(t.Exception!.InnerExceptions), CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
        return (held.Task, done);
    }

    /// <summary>
    /// An edit that makes a role run the site holds the role's row; a grant of that role to a remote
    /// account waits for it, then reads the edited role and is refused.
    /// </summary>
    [Fact]
    public async Task AGrantToARemoteAccount_WaitsForARoleEdit_AndIsRefused()
    {
        var (site, remote, readers) = await SeedRoleRaceAsync("editfirst");
        var release = new TaskCompletionSource();
        var (held, edit) = HoldOpen(
            site, (unit, ct) => TenantMembershipRepository.LockRoleEditAsync(unit, site.Tenant, readers, RunsTheSite, editor: null, Now, ct),
            release.Task);
        var editor = await held;

        var grant = site.Members.AddMemberAsync(Member(site, remote, [readers]), Ct);
        await PostgresLockWaits.UntilBlockedByAsync(database.AppConnectionString, editor, grant);
        release.SetResult();
        await edit;

        await Refused(() => grant);
        (await site.Members.FindMemberAsync(site.Tenant, remote, Ct)).Should().BeNull();
        (await site.Members.GetRoleAsync(site.Tenant, readers, Ct))!.Permissions.Should().Contain(Scope.MembersManage);
    }

    /// <summary>
    /// A grant of a role to a remote account holds the role's row; an edit that makes the role run the
    /// site waits for it, then sees the remote holder and is refused.
    /// </summary>
    [Fact]
    public async Task ARoleEdit_WaitsForAGrantToARemoteAccount_AndIsRefused()
    {
        var (site, remote, readers) = await SeedRoleRaceAsync("grantfirst");
        var release = new TaskCompletionSource();
        var (held, grant) = HoldOpen(
            site, (unit, ct) => new TenantMembershipRepository(unit, AccountLinkRoutes.Off).AddMemberAsync(Member(site, remote, [readers]), ct),
            release.Task);
        var granter = await held;

        var edit = TeamWrites.EditRoleAsync(site.Factory, site.Tenant, readers, RunsTheSite, site.Owner, Now);
        await PostgresLockWaits.UntilBlockedByAsync(database.AppConnectionString, granter, edit);
        release.SetResult();
        await grant;

        await Refused(() => edit);
        (await site.Members.FindMemberAsync(site.Tenant, remote, Ct))!.Roles.Select(r => r.RoleId).Should().Equal([readers]);
        (await site.Members.GetRoleAsync(site.Tenant, readers, Ct))!.Permissions.Should().Equal([Scope.GlucoseRead]);
    }

    /// <summary>A grant to an account of this server reads no role row under a lock, so it does not wait for the edit.</summary>
    [Fact]
    public async Task AGrantToALocalAccount_DoesNotWaitForARoleEdit()
    {
        var (site, _, readers) = await SeedRoleRaceAsync("localgrant");
        var local = await new SubjectRepository(site.Factory, AccountLinkRoutes.Off, time: TimeProvider.System).CreateAsync(new NewSubject("local"), Ct);
        var release = new TaskCompletionSource();
        var (held, edit) = HoldOpen(
            site, (unit, ct) => TenantMembershipRepository.LockRoleEditAsync(unit, site.Tenant, readers, RunsTheSite, editor: null, Now, ct),
            release.Task);
        var editor = await held;

        var grant = site.Members.AddMemberAsync(Member(site, local, [readers]), Ct);
        await FluentActions.Awaiting(() => PostgresLockWaits.UntilBlockedByAsync(database.AppConnectionString, editor, grant))
            .Should().ThrowAsync<InvalidOperationException>().WithMessage("The contender finished*");
        release.SetResult();
        await edit;

        (await grant).Should().BeTrue();
        (await site.Members.FindMemberAsync(site.Tenant, local, Ct))!.Holds(Scope.MembersManage).Should().BeTrue();
    }

    /// <summary>
    /// The role names a membership is read with count as the account's permissions do: a remote
    /// account's row that holds the owner role is not shown holding it.
    /// </summary>
    [Fact]
    public async Task TheRoleNamesOfARemoteAccount_AreOnlyTheRolesItMayHold()
    {
        var site = await SeedSiteAsync("rolenames");
        var remote = await Accounts().FindOrCreateAsync(await SeedPeerAsync("rolenames"), Guid.CreateVersion7(), "Follower", Ct);
        await ForceMembershipAsync(site, remote, site.OwnerRole, "[]");
        await NpgsqlTestCommands.ExecuteAsTenantAsync(
            database.MigratorConnectionString, site.Tenant,
            $"""
            INSERT INTO tenant_member_roles (id, tenant_member_id, tenant_role_id, sys_created_at)
            SELECT '{Guid.CreateVersion7()}', id, '{site.CaretakerRole}', now() FROM tenant_members
             WHERE tenant_id = '{site.Tenant}' AND subject_id = '{remote}';
            """);
        var caretaker = (await site.Members.GetRoleAsync(site.Tenant, site.CaretakerRole, Ct))!.Name;
        var owner = (await site.Members.GetRoleAsync(site.Tenant, site.OwnerRole, Ct))!.Name;

        (await site.Members.GetMemberRoleNamesAsync(site.Tenant, remote, Now, Ct)).Should().Equal([caretaker]);
        (await site.Members.GetMemberRoleNamesAsync(site.Tenant, site.Owner, Now, Ct)).Should().Equal([owner]);
    }

    [Fact]
    public async Task ARoleOnlyAccountsOfThisServerHold_MayBeMadeToRunTheSite()
    {
        var site = await SeedSiteAsync("localroleedit");
        var local = await new SubjectRepository(site.Factory, AccountLinkRoutes.Off, time: TimeProvider.System).CreateAsync(new NewSubject("local"), Ct);
        var readers = await site.Members.CreateRoleAsync(
            new NewTenantRole(site.Tenant, "Readers", "readers", null, [Scope.GlucoseRead], IsSystem: false), Ct);
        (await site.Members.AddMemberAsync(Member(site, local, [readers.Id]), Ct)).Should().BeTrue();

        (await TeamWrites.EditRoleAsync(
                site.Factory, site.Tenant, readers.Id,
                new TenantRoleEdit("Readers", "readers", null, [Scope.GlucoseRead, Scope.MembersManage]), site.Owner, Now))
            .Outcome.Should().Be(RoleChangeOutcome.Changed);
    }

    /// <summary>A remote account flagged platform admin anyway is not counted as one, so it never stands in for the last local one.</summary>
    [Fact]
    public async Task APlatformAdminFlagOnARemoteAccount_IsNotCounted()
    {
        var accounts = Accounts();
        var remote = await accounts.FindOrCreateAsync(await SeedPeerAsync("flagged"), Guid.CreateVersion7(), "Flagged Follower", Ct);
        var subjects = new SubjectRepository(new SuppliedContextFactory(() => Context(Guid.Empty)), AccountLinkRoutes.Off, time: TimeProvider.System);
        var before = await CountActivePlatformAdminsAsync();

        await using (var conn = await NpgsqlTestCommands.OpenAsync(database.MigratorConnectionString))
            await conn.ExecuteAsync("UPDATE subjects SET is_platform_admin = true WHERE id = @id;", ("id", remote));
        (await subjects.GrantPlatformAdminAsync([remote], Ct)).Should().Be(0, "only an account of this server is granted it");

        (await CountActivePlatformAdminsAsync()).Should().Be(before);
        if (before == 0)
        {
            (await subjects.AnyPlatformAdminAsync(Ct)).Should().BeFalse();
            (await subjects.EveryPlatformAdminIsStrandedAsync(Ct)).Should().BeFalse("no account of this server is a platform admin");
        }
    }

    /// <summary>The subjects the last-active-platform-admin guard counts (<see cref="PlatformAdminFilter.ActivePlatformAdmins"/>).</summary>
    private async Task<int> CountActivePlatformAdminsAsync()
    {
        await using var db = Context(Guid.Empty);
        return await db.Subjects.AsNoTracking().ActivePlatformAdmins().CountAsync(Ct);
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
