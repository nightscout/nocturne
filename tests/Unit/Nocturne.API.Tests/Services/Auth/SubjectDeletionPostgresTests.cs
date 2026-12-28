using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.API.Services.Auth;
using Nocturne.API.Services.Identity;
using Nocturne.API.Services.Wrapped;
using Nocturne.API.Tests.Services.Wrapped;
using Nocturne.Connectors.Core.Utilities;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Alerts;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.Identity;
using Nocturne.Core.Models.Wrapped;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Interceptors;
using Nocturne.Infrastructure.Data.Mappers;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Infrastructure.Data.Security;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Tests.Shared.Infrastructure;
using Npgsql;
using Xunit;
using Nocturne.API.Tests.Services.Identity;
using Nocturne.API.Tests.Infrastructure;

namespace Nocturne.API.Tests.Services.Auth;

/// <summary>
/// Deleting a subject on PostgreSQL under the runtime role and Row Level Security stops what they
/// made in every tenant they belong to, in the commit that removes the row: the guest links and
/// device credentials they made, the member invites they made, the alert channels they added and the
/// imports they started. The public year-in-review links they made go with them. A refused delete
/// stops none of it.
/// </summary>
[Trait("Category", "Integration")]
public class SubjectDeletionPostgresTests(SubjectDeletionPostgresTests.Database database)
    : IClassFixture<SubjectDeletionPostgresTests.Database>
{
    private static readonly CancellationToken Ct = CancellationToken.None;

    public sealed class Database() : MigratedDatabase("subject_deletion");

    private sealed record Site(Guid Tenant, Guid Owner, Guid CaretakerRole);

    private sealed record Made(Guid GuestLink, Guid DeviceCredential, Guid Invite, Guid Rule);

    private readonly GuestSessionCacheService _sessions = new(new MemoryCache(new MemoryCacheOptions()));

    private NocturneDbContext Context(Guid tenant) =>
        TestContexts.Context(database.AppConnectionString, tenant);

    private SuppliedContextFactory Contexts(Guid tenant) => new(() => Context(tenant));

    private static DateTime UtcNow => DateTime.UtcNow;

    /// <summary>A tenant with its seed roles and an owner, the data owner of the guest links made on it.</summary>
    private async Task<Site> SeedSiteAsync(string slug)
    {
        var tenant = Guid.NewGuid();
        await using (var conn = new NpgsqlConnection(database.MigratorConnectionString))
        {
            await conn.OpenAsync();
            await conn.SeedTenantAsync(tenant, $"{slug}-{tenant:N}", "subject-deletion-test");
        }

        var members = new TenantMembershipRepository(Contexts(tenant), AccountLinkRoutes.Off);
        await members.SeedRolesAsync(tenant, Ct);
        var ownerRole = (await members.FindRoleIdBySlugAsync(tenant, RoleSeeds.Owner, Ct))!.Value;
        var caretakerRole = (await members.FindRoleIdBySlugAsync(tenant, RoleSeeds.Caretaker, Ct))!.Value;
        var owner = await new SubjectRepository(Contexts(tenant), AccountLinkRoutes.Off, time: TimeProvider.System)
            .CreateAsync(new NewSubject($"{slug}-owner"), Ct);
        (await members.AddMemberAsync(new NewTenantMember(tenant, owner, [ownerRole]) { How = MembershipJoinHow.Direct, By = null }, Ct))
            .Should().BeTrue();
        return new Site(tenant, owner, caretakerRole);
    }

    private async Task<Guid> SeedMakerAsync(string slug, params Site[] sites)
    {
        var maker = await new SubjectRepository(Contexts(Guid.Empty), AccountLinkRoutes.Off, time: TimeProvider.System)
            .CreateAsync(new NewSubject($"{slug}-maker"), Ct);
        foreach (var site in sites)
        {
            (await new TenantMembershipRepository(Contexts(site.Tenant), AccountLinkRoutes.Off).AddMemberAsync(
                    new NewTenantMember(site.Tenant, maker, [site.CaretakerRole]) { How = MembershipJoinHow.Direct, By = site.Owner }, Ct))
                .Should().BeTrue();
        }

        return maker;
    }

    /// <summary>
    /// A live, activated guest link to <paramref name="site"/>'s owner's data, a device credential, an
    /// invite and an alert rule channel, all made by <paramref name="maker"/>, with the link's
    /// session cached as a request would leave it.
    /// </summary>
    private async Task<Made> MakeAsync(Site site, Guid maker)
    {
        var guestLink = Guid.CreateVersion7();
        var deviceCredential = Guid.CreateVersion7();
        await using (var db = Context(site.Tenant))
        {
            db.OAuthGrants.Add(new OAuthGrantEntity
            {
                Id = guestLink,
                TenantId = site.Tenant,
                SubjectId = site.Owner,
                CreatedBySubjectId = maker,
                GrantType = OAuthGrantTypes.Guest,
                Scopes = [Scope.GlucoseRead],
                TokenHash = guestLink.ToString("N"),
                ExpiresAt = UtcNow.AddDays(7),
                ActivatedAt = UtcNow.AddHours(-1),
            });
            db.OAuthGrants.Add(new OAuthGrantEntity
            {
                Id = deviceCredential,
                TenantId = site.Tenant,
                SubjectId = site.Owner,
                CreatedBySubjectId = maker,
                GrantType = OAuthGrantTypes.Direct,
                Scopes = [Scope.GlucoseRead],
                TokenHash = deviceCredential.ToString("N"),
                ExpiresAt = null,
            });
            await db.SaveChangesAsync();
        }

        (await GuestLinks(site).ValidateSessionAsync(guestLink, Ct)).Should().NotBeNull("the link is live before the delete");
        _sessions.Set(site.Tenant, guestLink, await GuestLinks(site).ValidateSessionAsync(guestLink, Ct));

        var invite = await Contexts(site.Tenant).StoreMemberInviteAsync(
            new NewMemberInvite(
                site.Tenant, maker, HashUtils.Sha256Hex($"token-{Guid.NewGuid():N}"), [site.CaretakerRole], null, null, false,
                UtcNow.AddDays(7), null, UtcNow, null),
            Ct);

        var rule = await new AlertRuleRepository(Contexts(site.Tenant), TimeProvider.System).CreateAsync(
            new NewAlertRule(
                new AlertRuleWrite(
                    "Urgent low", null, AlertConditionType.Threshold, """{"schema_version":2,"operator":"<","value":55}""",
                    RuleScopeClass.Low, AlertRuleSeverity.Critical, IsEnabled: true, SortOrder: 0,
                    AllowThroughDnd: true, AutoResolveEnabled: false, AutoResolveParams: null, ClientConfiguration: "{}"),
                [new AlertRuleChannelWrite(ChannelType.Webhook, "https://example.invalid/hook", maker, null, null)]),
            Ct);

        return new Made(guestLink, deviceCredential, invite, rule);
    }

    private GuestLinkService GuestLinks(Site site)
    {
        var contexts = Contexts(site.Tenant);
        return new GuestLinkService(
            contexts, new OAuthGrantRepository(contexts), new TenantMembershipRepository(contexts, AccountLinkRoutes.Off), _sessions, new GrantRevocationService(_sessions, new MemoryCache(new MemoryCacheOptions())),
            TimeProvider.System,
            NullLogger<GuestLinkService>.Instance);
    }

    private SubjectDeletion Deletion(
        IMemoryCache? routes = null, INocturneDbContextFactory? unit = null, SiteNotices? sites = null)
    {
        var contexts = Contexts(Guid.Empty);
        return new SubjectDeletion(
            unit ?? contexts,
            new SubjectRepository(contexts, AccountLinkRoutes.Off, time: TimeProvider.System),
            AccountLinkRoutes.Off,
            new GrantRevocationService(_sessions, routes ?? new MemoryCache(new MemoryCacheOptions())),
            new NoProviderGrants(),
            TimeProvider.System,
            InertTeamStaff.Announcer(),
            sites ?? InertTeamStaff.Sites(),
            NullLogger<SubjectDeletion>.Instance);
    }

    private async Task<OAuthGrantEntity> GrantAsync(Site site, Guid id)
    {
        await using var db = Context(site.Tenant);
        return await db.OAuthGrants.AsNoTracking().SingleAsync(g => g.Id == id);
    }

    private async Task<List<AuthAuditLogEntity>> AuditAsync(Site site, string eventType, Guid target)
    {
        await using var db = Context(site.Tenant);
        return await db.AuthAuditLog.AsNoTracking()
            .Where(a => a.TenantId == site.Tenant && a.EventType == eventType && a.TargetSubjectId == target)
            .ToListAsync();
    }

    /// <summary>A live import of Nightscout data into <paramref name="site"/> that <paramref name="starter"/> started.</summary>
    private async Task<Guid> StartImportAsync(Site site, Guid starter)
    {
        var source = Guid.CreateVersion7();
        var run = Guid.CreateVersion7();
        await using var db = Context(site.Tenant);
        db.MigrationSources.Add(new MigrationSourceEntity
        {
            Id = source, TenantId = site.Tenant, SourceIdentifier = $"https://{source:N}.example.invalid",
        });
        db.MigrationRuns.Add(new MigrationRunEntity
        {
            Id = run, SourceId = source, TenantId = site.Tenant, CreatedAt = UtcNow, StartedAt = UtcNow, State = "Running",
            StartedBySubjectId = starter,
        });
        await db.SaveChangesAsync();
        return run;
    }

    /// <summary>
    /// What <paramref name="maker"/> made on <paramref name="site"/> is as they left it: no link revoked
    /// or session evicted, no credential, channel or import capped, no invite revoked, and none of it audited.
    /// </summary>
    private async Task ShouldStopNothingAsync(Site site, Guid maker, Made made, Guid import)
    {
        var link = await GrantAsync(site, made.GuestLink);
        link.RevokedAt.Should().BeNull();
        link.CreatedBySubjectId.Should().Be(maker);
        _sessions.TryGet(site.Tenant, made.GuestLink, out _).Should().BeTrue("no session is evicted");
        (await GuestLinks(site).ValidateSessionAsync(made.GuestLink, Ct)).Should().NotBeNull();
        (await GrantAsync(site, made.DeviceCredential)).ExpiresAt.Should().BeNull();

        await using var db = Context(site.Tenant);
        (await db.AlertRuleChannels.AsNoTracking().SingleAsync(c => c.AlertRuleId == made.Rule)).StopsAt.Should().BeNull();
        (await db.MemberInvites.AsNoTracking().SingleAsync(i => i.Id == made.Invite)).RevokedAt.Should().BeNull();
        (await db.MigrationRuns.AsNoTracking().SingleAsync(r => r.Id == import)).StarterAccessEndsAt.Should().BeNull();
        string[] stops =
        [
            AuthAuditEventType.GuestLinkRevoked, AuthAuditEventType.DeviceCredentialCapped,
            AuthAuditEventType.MemberInviteRevoked, AuthAuditEventType.MemberRemoved,
        ];
        (await db.AuthAuditLog.AsNoTracking()
                .AnyAsync(a => a.TenantId == site.Tenant && a.TargetSubjectId == maker && stops.Contains(a.EventType)))
            .Should().BeFalse();
    }

    [Fact]
    public async Task ADeletionRefusedForTheLastOwnerStopsNothingTheyMadeInAnyTenant()
    {
        var home = await SeedSiteAsync("refused-owner-home");
        var owned = await SeedSiteAsync("refused-owner-owned");
        var maker = owned.Owner;
        (await new TenantMembershipRepository(Contexts(home.Tenant), AccountLinkRoutes.Off).AddMemberAsync(
                new NewTenantMember(home.Tenant, maker, [home.CaretakerRole]) { How = MembershipJoinHow.Direct, By = home.Owner }, Ct))
            .Should().BeTrue();
        var madeAtHome = await MakeAsync(home, maker);
        var madeOwned = await MakeAsync(owned, maker);
        var importAtHome = await StartImportAsync(home, maker);
        var importOwned = await StartImportAsync(owned, maker);

        (await Deletion().DeleteAsync(maker, evenLastOwner: false, Ct)).Change.Should().BeOfType<SubjectChange.LastOwnerOf>()
            .Which.OwnedTenants.Select(t => t.TenantId).Should().Equal(owned.Tenant);

        await ShouldStopNothingAsync(home, maker, madeAtHome, importAtHome);
        await ShouldStopNothingAsync(owned, maker, madeOwned, importOwned);
    }

    [Theory]
    [InlineData(nameof(ApprovalStatus.Pending), true)]
    [InlineData(nameof(ApprovalStatus.Approved), false)]
    public async Task ADeletionOfAWaitingRequestDeletesOnlyWhileItWaits(string status, bool deleted)
    {
        var site = await SeedSiteAsync("only-pending");
        var maker = await SeedMakerAsync("only-pending", site);
        await using (var db = Context(site.Tenant))
            await db.Subjects.Where(s => s.Id == maker).ExecuteUpdateAsync(s => s.SetProperty(x => x.ApprovalStatus, status));

        var change = (await Deletion().DeletePendingAsync(maker, Ct)).Change;

        change.Should().BeOfType(deleted ? typeof(SubjectChange.Changed) : typeof(SubjectChange.NotFound));
        await using var read = Context(site.Tenant);
        (await read.Subjects.AnyAsync(s => s.Id == maker)).Should().Be(!deleted);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ADeletionRefusedForTheLastManagerOfATeamStopsAndRemovesNothing(bool evenLastOwner)
    {
        var site = await SeedSiteAsync($"refused-manager-{evenLastOwner}");
        var maker = await SeedMakerAsync($"refused-manager-{evenLastOwner}", site);
        var made = await MakeAsync(site, maker);
        var import = await StartImportAsync(site, maker);
        var team = Guid.CreateVersion7();
        await using (var conn = new NpgsqlConnection(database.MigratorConnectionString))
        {
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO teams (id, name) VALUES (@team, 'Clinic');
                INSERT INTO team_members (id, team_id, subject_id, kind, limit_to_24_hours)
                VALUES (gen_random_uuid(), @team, @manager, 'manager', false), (gen_random_uuid(), @team, @staff, 'staff', false);
                """;
            cmd.Parameters.Add(new NpgsqlParameter("@team", team));
            cmd.Parameters.Add(new NpgsqlParameter("@manager", maker));
            cmd.Parameters.Add(new NpgsqlParameter("@staff", site.Owner));
            await cmd.ExecuteNonQueryAsync();
        }

        (await Deletion().DeleteAsync(maker, evenLastOwner, Ct)).Change.Should().BeOfType<SubjectChange.LastManagerOf>()
            .Which.ManagedTeams.Select(t => t.TeamId).Should().Equal(team);

        await ShouldStopNothingAsync(site, maker, made, import);
        (await new TenantMembershipRepository(Contexts(site.Tenant), AccountLinkRoutes.Off).FindMemberAsync(site.Tenant, maker, Ct))
            .Should().NotBeNull("a refused delete removes no membership");
    }

    [Fact]
    public async Task ADeletionThatLandedAndThrewStillDropsTheSessionsItStopped()
    {
        var site = await SeedSiteAsync("landed");
        var maker = await SeedMakerAsync("landed", site);
        var made = await MakeAsync(site, maker);
        var toTheirData = Guid.CreateVersion7();
        await using (var db = Context(site.Tenant))
        {
            db.OAuthGrants.Add(new OAuthGrantEntity
            {
                Id = toTheirData,
                TenantId = site.Tenant,
                SubjectId = maker,
                CreatedBySubjectId = site.Owner,
                GrantType = OAuthGrantTypes.Guest,
                Scopes = [Scope.GlucoseRead],
                TokenHash = toTheirData.ToString("N"),
                ExpiresAt = UtcNow.AddDays(7),
                ActivatedAt = UtcNow.AddHours(-1),
            });
            await db.SaveChangesAsync();
        }

        _sessions.Set(site.Tenant, toTheirData, null);
        var fault = TransactionFaultOptions.LandedCommitThrows();
        var unit = new SuppliedContextFactory(() => TestContexts.Context(database.AppConnectionString, Guid.Empty, [fault]));

        var delete = () => Deletion(unit: unit).DeleteAsync(maker, evenLastOwner: false, Ct);

        await delete.Should().ThrowAsync<IOException>();
        fault.Fired.Should().BeTrue();
        _sessions.TryGet(site.Tenant, made.GuestLink, out _).Should().BeFalse();
        _sessions.TryGet(site.Tenant, toTheirData, out _).Should().BeFalse("the delete removes the grants of the subject by cascade");
    }

    /// <summary>
    /// The delete is held at the subject's membership row, which it removes after it has saved the stop.
    /// Another connection then finds the channel's row written but not committed, and reads it running
    /// beside the subject, so no reader can see the channel stopped while the subject exists.
    /// </summary>
    [Fact]
    public async Task WhatADeletionStopsIsNeverSeenStoppedWhileTheSubjectExists()
    {
        var site = await SeedSiteAsync("one-commit");
        var maker = await SeedMakerAsync("one-commit", site);
        var made = await MakeAsync(site, maker);

        await using var holder = Context(site.Tenant);
        await using var held = await holder.Database.BeginTransactionAsync();
        await holder.Database.ExecuteSqlAsync(
            $"SELECT 1 FROM tenant_members WHERE tenant_id = {site.Tenant} AND subject_id = {maker} FOR UPDATE", Ct);
        var deletion = Task.Run(() => Deletion().DeleteAsync(maker, evenLastOwner: false, Ct));
        await PostgresLockWaits.UntilBlockedByAsync(
            database.AppConnectionString, ((NpgsqlConnection)holder.Database.GetDbConnection()).ProcessID, deletion);

        await using (var reader = Context(site.Tenant))
        {
            await using var reading = await reader.Database.BeginTransactionAsync();
            var claim = () => reader.Database.ExecuteSqlAsync(
                $"SELECT 1 FROM alert_rule_channels WHERE alert_rule_id = {made.Rule} FOR UPDATE NOWAIT");
            (await claim.Should().ThrowAsync<PostgresException>())
                .Which.SqlState.Should().Be(PostgresErrorCodes.LockNotAvailable, "the delete has written the channel's stop");
        }

        await using (var reader = Context(site.Tenant))
        {
            (await reader.AlertRuleChannels.AsNoTracking().SingleAsync(c => c.AlertRuleId == made.Rule)).StopsAt.Should().BeNull();
            (await reader.Subjects.AsNoTracking().AnyAsync(s => s.Id == maker)).Should().BeTrue();
        }

        _sessions.TryGet(site.Tenant, made.GuestLink, out _).Should().BeTrue("a session is evicted only once the delete commits");

        await held.RollbackAsync();
        (await deletion).Change.Should().BeOfType<SubjectChange.Changed>();
        await using var after = Context(site.Tenant);
        (await after.AlertRuleChannels.AsNoTracking().SingleAsync(c => c.AlertRuleId == made.Rule)).StopsAt.Should().NotBeNull();
        (await after.Subjects.AsNoTracking().AnyAsync(s => s.Id == maker)).Should().BeFalse();
        _sessions.TryGet(site.Tenant, made.GuestLink, out _).Should().BeFalse();
    }

    /// <summary>
    /// A write that caps what a member made does so under their membership lock, so the delete must not
    /// hold a row of theirs while it waits for that lock: held there, it has written none.
    /// </summary>
    [Fact]
    public async Task ADeletionWaitingForAMembershipLockHoldsNoRowItStops()
    {
        var site = await SeedSiteAsync("stop-after-locks");
        var maker = await SeedMakerAsync("stop-after-locks", site);
        var made = await MakeAsync(site, maker);

        await using var holder = Context(site.Tenant);
        await using var held = await holder.Database.BeginTransactionAsync();
        await holder.LockMembershipAsync(site.Tenant, maker, Ct);
        var deletion = Task.Run(() => Deletion().DeleteAsync(maker, evenLastOwner: false, Ct));
        await PostgresLockWaits.UntilBlockedByAsync(
            database.AppConnectionString, ((NpgsqlConnection)holder.Database.GetDbConnection()).ProcessID, deletion);

        await using (var reader = Context(site.Tenant))
        {
            await using var reading = await reader.Database.BeginTransactionAsync();
            await reader.Database.ExecuteSqlAsync(
                $"SELECT 1 FROM alert_rule_channels WHERE alert_rule_id = {made.Rule} FOR UPDATE NOWAIT", Ct);
            await reader.Database.ExecuteSqlAsync(
                $"SELECT 1 FROM oauth_grants WHERE id IN ({made.GuestLink}, {made.DeviceCredential}) FOR UPDATE NOWAIT", Ct);
            await reader.Database.ExecuteSqlAsync(
                $"SELECT 1 FROM member_invites WHERE id = {made.Invite} FOR UPDATE NOWAIT", Ct);
        }

        await held.RollbackAsync();
        (await deletion).Change.Should().BeOfType<SubjectChange.Changed>();
    }

    [Fact]
    public async Task DeletingASubjectRevokesTheGuestLinksTheyMadeInEveryTenantAndRefusesASessionOnEither()
    {
        var first = await SeedSiteAsync("del-links-a");
        var second = await SeedSiteAsync("del-links-b");
        var maker = await SeedMakerAsync("del-links", first, second);
        var madeOnFirst = await MakeAsync(first, maker);
        var madeOnSecond = await MakeAsync(second, maker);

        (await Deletion().DeleteAsync(maker, evenLastOwner: false, Ct)).Change.Should().BeOfType<SubjectChange.Changed>();

        foreach (var (site, made) in new[] { (first, madeOnFirst), (second, madeOnSecond) })
        {
            var link = await GrantAsync(site, made.GuestLink);
            link.RevokedAt.Should().NotBeNull();
            link.CreatedBySubjectId.Should().BeNull("the delete clears the maker once the link is revoked");
            _sessions.TryGet(site.Tenant, made.GuestLink, out _).Should().BeFalse("the cached session is evicted");
            (await GuestLinks(site).ValidateSessionAsync(made.GuestLink, Ct)).Should().BeNull();
            (await AuditAsync(site, AuthAuditEventType.GuestLinkRevoked, maker)).Should().ContainSingle();
        }
    }

    [Fact]
    public async Task DeletingASubjectEndsTheDeviceCredentialsTheyMadeAndStopsTheAlertChannelsAndImportsTheyAdded()
    {
        var site = await SeedSiteAsync("del-made");
        var maker = await SeedMakerAsync("del-made", site);
        var made = await MakeAsync(site, maker);
        var import = await StartImportAsync(site, maker);
        var before = UtcNow;

        (await Deletion().DeleteAsync(maker, evenLastOwner: false, Ct)).Change.Should().BeOfType<SubjectChange.Changed>();

        (await GrantAsync(site, made.DeviceCredential)).ExpiresAt.Should().NotBeNull().And.BeOnOrBefore(UtcNow).And.BeOnOrAfter(before);
        (await AuditAsync(site, AuthAuditEventType.DeviceCredentialCapped, maker)).Should().ContainSingle();
        await using var db = Context(site.Tenant);
        var channel = await db.AlertRuleChannels.AsNoTracking().SingleAsync(c => c.AlertRuleId == made.Rule);
        channel.StopsAt.Should().NotBeNull().And.BeOnOrBefore(UtcNow).And.BeOnOrAfter(before);
        (await db.MigrationRuns.AsNoTracking().SingleAsync(r => r.Id == import)).StarterAccessEndsAt
            .Should().NotBeNull().And.BeOnOrBefore(UtcNow).And.BeOnOrAfter(before);
    }

    [Fact]
    public async Task DeletingASubjectRevokesTheLiveInvitesTheyMadeInEveryTenant()
    {
        var first = await SeedSiteAsync("del-invites-a");
        var second = await SeedSiteAsync("del-invites-b");
        var maker = await SeedMakerAsync("del-invites", first, second);
        await MakeAsync(first, maker);
        await MakeAsync(second, maker);

        (await Deletion().DeleteAsync(maker, evenLastOwner: false, Ct)).Change.Should().BeOfType<SubjectChange.Changed>();

        foreach (var site in new[] { first, second })
        {
            (await AuditAsync(site, AuthAuditEventType.MemberInviteRevoked, maker)).Should().ContainSingle();
            await using var db = Context(site.Tenant);
            (await db.MemberInvites.AnyAsync(i => i.CreatedBySubjectId == maker)).Should().BeFalse();
        }
    }

    /// <summary>
    /// A live public year-in-review link to <paramref name="site"/> made by <paramref name="maker"/>, with its
    /// images and route; returns its id and token.
    /// </summary>
    private async Task<(Guid Link, string Token)> MakeWrappedLinkAsync(Site site, Guid maker, WrappedSlideKind slideKind)
    {
        var link = Guid.CreateVersion7();
        var token = new ShareTokenGenerator().Generate();
        var expiresAt = UtcNow.AddDays(30);
        await using var db = Context(site.Tenant);
        db.WrappedLinks.Add(new WrappedLinkEntity
        {
            Id = link,
            TenantId = site.Tenant,
            CreatedBySubjectId = maker,
            Kind = WrappedLinkEntity.CardKind,
            Year = 2026,
            SlideKind = WrappedLinkMapper.ToColumn(slideKind),
            Payload = WrappedLinkPayload.Write(
                WrappedPublicSnapshot.CardOf(WrappedPublicSnapshot.Strip(WrappedTestStories.Full()), slideKind)!),
            CreatedAt = UtcNow,
            ExpiresAt = expiresAt,
            Images =
            [
                new WrappedLinkImageEntity
                {
                    LinkId = link, TenantId = site.Tenant, Format = WrappedLinkImageEntity.CardFormat,
                    Data = [1, 2, 3], ByteSize = 3, Sha256 = new string('a', 64),
                },
            ],
        });
        db.WrappedLinkRoutes.Add(new WrappedLinkRouteEntity
        {
            TokenHash = CredentialHash.ShareToken(token), TenantId = site.Tenant, LinkId = link, ExpiresAt = expiresAt,
        });
        await db.SaveChangesAsync();
        return (link, token);
    }

    /// <summary>
    /// The link a deleted person made goes with them: the link, its images and its route, so its token serves
    /// nothing, even through a route the reader still holds in memory. A link they revoked for another member
    /// stays, revoked, with no revoker named.
    /// </summary>
    [Fact]
    public async Task DeletingASubjectRemovesThePublicLinksTheyMadeAndTheirTokenServesNothing()
    {
        var site = await SeedSiteAsync("del-wrapped");
        var maker = await SeedMakerAsync("del-wrapped-leaver", site);
        var stayer = await SeedMakerAsync("del-wrapped-stayer", site);
        var (made, token) = await MakeWrappedLinkAsync(site, maker, WrappedSlideKind.Cover);
        var (kept, keptToken) = await MakeWrappedLinkAsync(site, stayer, WrappedSlideKind.Cover);
        var (revoked, _) = await MakeWrappedLinkAsync(site, stayer, WrappedSlideKind.Readings);
        await using (var db = Context(site.Tenant))
        {
            var row = await db.WrappedLinks.SingleAsync(l => l.Id == revoked);
            row.RevokedAt = UtcNow;
            row.RevokedBySubjectId = maker;
            row.Payload = null;
            await db.SaveChangesAsync();
        }

        var platform = Contexts(Guid.Empty);
        var routes = new MemoryCache(new MemoryCacheOptions());
        var reader = new WrappedPublicReader(platform, new TenantRepository(platform), routes, TimeProvider.System);
        (await reader.ReadAsync(token, Ct)).Should().NotBeNull("the link is live, and its route is now held in memory");
        (await reader.ReadAsync(keptToken, Ct)).Should().NotBeNull();
        routes.Count.Should().Be(2);

        (await Deletion(routes).DeleteAsync(maker, evenLastOwner: false, Ct)).Change.Should().BeOfType<SubjectChange.Changed>();

        routes.Count.Should().Be(1, "the deleted person's route is evicted after the commit");
        (await AuditAsync(site, AuthAuditEventType.WrappedLinkRevoked, maker)).Should()
            .ContainSingle("the revoke is recorded before the deletion scrubs the row's details");
        (await reader.ReadAsync(token, Ct)).Should().BeNull();
        (await reader.ReadImageAsync(token, WrappedCardFormat.Card, [], Ct)).Should().BeNull();
        (await reader.ReadAsync(keptToken, Ct)).Should().NotBeNull("another member's link is left live");
        await using var after = Context(site.Tenant);
        (await after.WrappedLinks.AnyAsync(l => l.Id == made)).Should().BeFalse();
        (await after.WrappedLinkImages.AnyAsync(i => i.LinkId == made)).Should().BeFalse();
        (await after.WrappedLinkRoutes.AnyAsync(r => r.LinkId == made)).Should().BeFalse();
        (await after.WrappedLinkRoutes.AnyAsync(r => r.LinkId == kept)).Should().BeTrue();
        (await after.WrappedLinks.SingleAsync(l => l.Id == revoked)).RevokedBySubjectId.Should().BeNull();
    }

    /// <summary>
    /// The commit lands and then reports failure, as a lost acknowledgement does. The delete is judged by
    /// whether its transaction committed, so it is not replayed into a not-found answer, and what follows
    /// a commit runs once: the sessions of what the person made are evicted, the deletion is audited and
    /// the notices it removed are broadcast.
    /// </summary>
    [Fact]
    public async Task ADeletionWhoseCommitLandedButReportedFailureStillEvictsAuditsAndBroadcastsOnce()
    {
        var site = await SeedSiteAsync("lost-ack");
        var maker = await SeedMakerAsync("lost-ack", site);
        var made = await MakeAsync(site, maker);
        var notice = await SeedNoticeNamingAsync(site, maker);
        var told = new List<(Guid Tenant, string UserId, Guid NoticeId)>();
        var fault = new FirstTransactionFault(TransactionFault.AfterCommit);
        var lossy = new SuppliedContextFactory(() => TestContexts.Context(
            database.AppConnectionString, Guid.Empty, [fault], o => o.ExecutionStrategy(d => new RetryOnTransientFault(d))));

        var outcome = await Deletion(
            unit: lossy,
            sites: new SiteNotices(
                new TenantRepository(Contexts(Guid.Empty)),
                SubjectDeletionTests.Hubs((tenant, userId, removed) => told.Add((tenant, userId, removed.Id))))).DeleteAsync(maker, evenLastOwner: false, Ct);

        fault.Fired.Should().BeTrue();
        outcome.Change.Should().BeOfType<SubjectChange.Changed>();
        await using var after = Context(Guid.Empty);
        (await after.Subjects.AsNoTracking().AnyAsync(s => s.Id == maker)).Should().BeFalse();
        _sessions.TryGet(site.Tenant, made.GuestLink, out _).Should().BeFalse("the cached session is evicted");
        (await after.AuthAuditLog.AsNoTracking()
                .CountAsync(a => a.EventType == AuthAuditEventType.SubjectDeleted && a.TargetSubjectId == maker))
            .Should().Be(1);
        told.Should().Equal((site.Tenant, site.Owner.ToString(), notice));
    }

    [Fact]
    public async Task ADeletionWhoseAuditRowIsRefused_DeletesNothingAndStopsNothing()
    {
        var site = await SeedSiteAsync("row-refused");
        var maker = await SeedMakerAsync("row-refused", site);
        var made = await MakeAsync(site, maker);

        await using (await RowRefusal.OfSubjectDeletedAsync(database.MigratorConnectionString, maker))
        {
            var delete = () => Deletion().DeleteAsync(maker, evenLastOwner: false, Ct);

            await delete.Should().ThrowAsync<DbUpdateException>();
        }

        await using var after = Context(Guid.Empty);
        (await after.Subjects.AsNoTracking().AnyAsync(s => s.Id == maker)).Should().BeTrue();
        (await GrantAsync(site, made.GuestLink)).RevokedAt.Should().BeNull();
        (await GuestLinks(site).ValidateSessionAsync(made.GuestLink, Ct)).Should().NotBeNull();
    }

    /// <summary>A commit that rolled back is replayed, not taken as landed: the delete happens once, by the replay.</summary>
    [Fact]
    public async Task ADeletionWhoseCommitRolledBackIsReplayedAndStillEvictsAndAudits()
    {
        var site = await SeedSiteAsync("rolled-back");
        var maker = await SeedMakerAsync("rolled-back", site);
        var made = await MakeAsync(site, maker);
        var fault = new FirstTransactionFault(TransactionFault.BeforeCommit);
        var lossy = new SuppliedContextFactory(() => TestContexts.Context(
            database.AppConnectionString, Guid.Empty, [fault], o => o.ExecutionStrategy(d => new RetryOnTransientFault(d))));

        var outcome = await Deletion(unit: lossy).DeleteAsync(maker, evenLastOwner: false, Ct);

        fault.Fired.Should().BeTrue();
        outcome.Change.Should().BeOfType<SubjectChange.Changed>();
        await using var after = Context(Guid.Empty);
        (await after.Subjects.AsNoTracking().AnyAsync(s => s.Id == maker)).Should().BeFalse("the replay deleted the subject");
        _sessions.TryGet(site.Tenant, made.GuestLink, out _).Should().BeFalse();
        (await after.AuthAuditLog.AsNoTracking()
                .CountAsync(a => a.EventType == AuthAuditEventType.SubjectDeleted && a.TargetSubjectId == maker))
            .Should().Be(1);
    }

    /// <summary>A membership request by <paramref name="requester"/> and the owner's notice of it.</summary>
    private async Task<Guid> SeedNoticeNamingAsync(Site site, Guid requester)
    {
        var request = Guid.CreateVersion7();
        var notice = Guid.CreateVersion7();
        await using var db = Context(site.Tenant);
        db.MembershipRequests.Add(new MembershipRequestEntity { Id = request, TenantId = site.Tenant, SubjectId = requester });
        db.InAppNotifications.Add(new InAppNotificationEntity
        {
            Id = notice,
            TenantId = site.Tenant,
            UserId = site.Owner.ToString(),
            Type = InAppNotificationType.MembershipRequested.ToWireString(),
            Title = "Request",
            SourceId = request.ToString(),
        });
        await db.SaveChangesAsync();
        return notice;
    }

    [Fact]
    public async Task DeletingASubjectLeavesWhatAnotherMemberMadeLive()
    {
        var site = await SeedSiteAsync("del-other");
        var maker = await SeedMakerAsync("del-other-leaver", site);
        var stayer = await SeedMakerAsync("del-other-stayer", site);
        var kept = await MakeAsync(site, stayer);

        (await Deletion().DeleteAsync(maker, evenLastOwner: false, Ct)).Change.Should().BeOfType<SubjectChange.Changed>();

        var link = await GrantAsync(site, kept.GuestLink);
        link.RevokedAt.Should().BeNull();
        link.CreatedBySubjectId.Should().Be(stayer);
        (await GuestLinks(site).ValidateSessionAsync(kept.GuestLink, Ct)).Should().NotBeNull();
        (await GrantAsync(site, kept.DeviceCredential)).ExpiresAt.Should().BeNull();
        await using var db = Context(site.Tenant);
        (await db.AlertRuleChannels.AsNoTracking().SingleAsync(c => c.AlertRuleId == kept.Rule)).StopsAt.Should().BeNull();
        (await db.MemberInvites.AsNoTracking().SingleAsync(i => i.Id == kept.Invite)).RevokedAt.Should().BeNull();
    }
}
