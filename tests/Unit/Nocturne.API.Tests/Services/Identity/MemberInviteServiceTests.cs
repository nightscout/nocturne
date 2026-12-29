using Nocturne.API.Extensions;
using Microsoft.Extensions.Caching.Memory;
using Nocturne.API.Services.Auth;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Nocturne.Connectors.Core.Utilities;
using Nocturne.API.Services.Identity;
using Nocturne.API.Tests.Infrastructure;
using Nocturne.Core.Contracts.Auth;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.Identity;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;
using Nocturne.Infrastructure.Data.Repositories;

namespace Nocturne.API.Tests.Services.Identity;

public class MemberInviteServiceTests : IDisposable
{
    private readonly SqliteTestDatabase _db;
    private readonly NocturneDbContext _dbContext;
    private readonly Mock<IJwtService> _jwtService;
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 10, 29, 12, 0, 0, TimeSpan.Zero));
    private readonly Mock<Nocturne.Core.Contracts.Identity.ITeamRepository> _teams = new();
    private readonly MemberInviteService _service;

    private readonly Guid _tenantId = Guid.CreateVersion7();
    private readonly Guid _creatorSubjectId = Guid.CreateVersion7();
    private readonly Guid _acceptorSubjectId = Guid.CreateVersion7();
    private Guid _followerRoleId;

    /// <summary>Granter permissions of a tenant owner: satisfies any grant the invite can carry.</summary>
    private static readonly string[] OwnerPermissions = [Scope.FullAccess];

    private const string FakeToken = "fake-random-token-abc123";
    private static readonly string FakeTokenHash = HashUtils.Sha256Hex(FakeToken);
    private const string BaseUrl = "https://app.nocturnecgm.com";

    public MemberInviteServiceTests()
    {
        _db = TestDbContextFactory.CreateSqlite();

        _dbContext = _db.CreateContext();
        // member_invites is tenant-scoped, so the context carries the tenant the request resolved
        // to. In the app TenantResolutionMiddleware pins it before any handler runs; here it stands
        // in for that pin, and without it every read below is filtered to nothing.
        _dbContext.TenantId = _tenantId;

        _jwtService = new Mock<IJwtService>();
        _jwtService.Setup(j => j.GenerateRefreshToken()).Returns(FakeToken);

        _service = new MemberInviteService(
            new TenantMembershipRepository(_dbContext.AsFactory(), AccountLinkRoutes.Off), new MemberInviteRepository(_dbContext.AsFactory()), new SubjectRepository(_dbContext.AsFactory(), AccountLinkRoutes.Off, time: TimeProvider.System),
            _jwtService.Object,
            new TenantRoleService(new TenantMembershipRepository(_dbContext.AsFactory(), AccountLinkRoutes.Off), _time, Moq.Mock.Of<Nocturne.Core.Contracts.Identity.IMemberInviteRepository>(), new Nocturne.Infrastructure.Data.Repositories.TeamRepository(_dbContext.AsFactory()), _dbContext.AsFactory(), new Nocturne.API.Services.Auth.GrantRevocationService(new Nocturne.API.Services.Auth.GuestSessionCacheService(new Microsoft.Extensions.Caching.Memory.MemoryCache(new Microsoft.Extensions.Caching.Memory.MemoryCacheOptions())), new Microsoft.Extensions.Caching.Memory.MemoryCache(new Microsoft.Extensions.Caching.Memory.MemoryCacheOptions()))),
            _time,
            TestDirectMembership.Build(_dbContext.AsFactory(), _time, announcer: InertTeamStaff.Announcer(_teams)));

        // Seed tenant and subjects
        SeedData();
    }

    private void SeedData()
    {
        _dbContext.Tenants.Add(new TenantEntity
        {
            Id = _tenantId,
            Slug = "test",
            DisplayName = "Test Tenant",
        });

        _dbContext.Subjects.Add(new SubjectEntity
        {
            Id = _creatorSubjectId,
            Name = "Creator User",
        });

        _dbContext.Subjects.Add(new SubjectEntity
        {
            Id = _acceptorSubjectId,
            Name = "Acceptor User",
        });

        // An invite lives only while its maker is a member in force who may give what it gives.
        _dbContext.TenantMembers.Add(new TenantMemberEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = _tenantId,
            SubjectId = _creatorSubjectId,
            DirectPermissions = [Scope.FullAccess],
        });

        // Seed a follower role for the tenant
        _followerRoleId = Guid.CreateVersion7();
        _dbContext.TenantRoles.Add(new TenantRoleEntity
        {
            Id = _followerRoleId,
            TenantId = _tenantId,
            Name = "Follower",
            Slug = "follower",
            Permissions = [Scope.GlucoseRead, Scope.ReportsRead],
            IsSystem = true,
            SysCreatedAt = DateTime.UtcNow,
            SysUpdatedAt = DateTime.UtcNow,
        });

        _dbContext.SaveChanges();
    }

    public void Dispose()
    {
        _dbContext.Dispose();
        _db.Dispose();
    }

    [Fact]
    public async Task AcceptInviteAsync_givesTheMembershipTheInvitesEndAndListsItOnTheInvite()
    {
        var end = _time.GetUtcNow().UtcDateTime.AddDays(30);
        await _service.CreateInviteAsync(_tenantId, _creatorSubjectId, OwnerPermissions, [_followerRoleId], accessEndsAt: end, baseUrl: BaseUrl, maker: null);

        (await _service.GetInvitesForTenantAsync(_tenantId)).Should().ContainSingle().Which.AccessEndsAt.Should().Be(end);
        (await _service.AcceptInviteAsync(FakeToken, _acceptorSubjectId, _tenantId)).Success.Should().BeTrue();

        (await _dbContext.TenantMembers.AsNoTracking().SingleAsync(m => m.SubjectId == _acceptorSubjectId))
            .AccessEndsAt.Should().Be(end);
    }

    [Fact]
    public async Task AcceptInviteAsync_recountsTheTeamStaffOfTheSiteAndARefusalDoesNot()
    {
        await _service.CreateInviteAsync(_tenantId, _creatorSubjectId, OwnerPermissions, [_followerRoleId], null, baseUrl: BaseUrl, maker: null);
        (await _service.AcceptInviteAsync(FakeToken, _acceptorSubjectId, Guid.CreateVersion7())).Success.Should().BeFalse();
        RecountedSite(Times.Never());

        (await _service.AcceptInviteAsync(FakeToken, _acceptorSubjectId, _tenantId)).Success.Should().BeTrue();

        RecountedSite(Times.Once());
    }

    private void RecountedSite(Times times) =>
        _teams.Verify(t => t.ListAccessOfTenantAsync(_tenantId, It.IsAny<DateTime>(), It.IsAny<CancellationToken>()), times);

    [Fact]
    public async Task AcceptInviteAsync_byASubjectWhoseMembershipHasEnded_replacesItWithOneNewMembership()
    {
        var endedId = Guid.CreateVersion7();
        _dbContext.TenantMembers.Add(new TenantMemberEntity
        {
            Id = endedId,
            TenantId = _tenantId,
            SubjectId = _acceptorSubjectId,
            AccessEndsAt = _time.GetUtcNow().UtcDateTime.AddDays(-1),
        });
        await _dbContext.SaveChangesAsync();
        await _service.CreateInviteAsync(_tenantId, _creatorSubjectId, OwnerPermissions, [_followerRoleId], null, baseUrl: BaseUrl, maker: null);

        var result = await _service.AcceptInviteAsync(FakeToken, _acceptorSubjectId, _tenantId);

        result.Success.Should().BeTrue();
        var rows = await _dbContext.TenantMembers.AsNoTracking().Where(m => m.SubjectId == _acceptorSubjectId).ToListAsync();
        rows.Should().ContainSingle().Which.Should().Match<TenantMemberEntity>(m => m.Id != endedId && m.AccessEndsAt == null);
    }

    [Fact]
    public async Task AcceptInviteAsync_whenTheAccessItGivesHasAlreadyEnded_isRefused()
    {
        await _service.CreateInviteAsync(
            _tenantId, _creatorSubjectId, OwnerPermissions, [_followerRoleId], accessEndsAt: _time.GetUtcNow().UtcDateTime.AddHours(1), baseUrl: BaseUrl, maker: null);
        _time.Advance(TimeSpan.FromHours(1));

        var result = await _service.AcceptInviteAsync(FakeToken, _acceptorSubjectId, _tenantId);

        result.ErrorCode.Should().Be("access_ended");
        (await _dbContext.TenantMembers.AnyAsync(m => m.SubjectId == _acceptorSubjectId)).Should().BeFalse();
    }

    [Fact]
    public async Task CreateInviteAsync_refusesAnOwnerInviteWithAnEnd()
    {
        var ownerRole = Guid.CreateVersion7();
        _dbContext.TenantRoles.Add(new TenantRoleEntity
        {
            Id = ownerRole, TenantId = _tenantId, Name = "Owner", Slug = RoleSeeds.Owner, Permissions = [Scope.FullAccess], IsSystem = true,
        });
        await _dbContext.SaveChangesAsync();

        var act = () => _service.CreateInviteAsync(
            _tenantId, _creatorSubjectId, OwnerPermissions, [ownerRole], accessEndsAt: _time.GetUtcNow().UtcDateTime.AddDays(1), baseUrl: BaseUrl, maker: null);

        (await act.Should().ThrowAsync<InputRefusedException>()).Which.Message.Should().Be(AccessEndRequest.OwnerDetail);
    }

    [Fact]
    public async Task CreateInviteAsync_byAMakerWhoIsNoMember_givesNoInviteAndAuditsNone()
    {
        (await _service.CreateInviteAsync(
            _tenantId, _acceptorSubjectId, OwnerPermissions, [_followerRoleId], null, baseUrl: BaseUrl, maker: null))
            .Should().Be(new MemberInviteOutcome(null, MemberInviteCreationRefusal.MakerNotInForce));

        (await _service.GetInvitesForTenantAsync(_tenantId)).Should().BeEmpty();
        (await _dbContext.AuthAuditLog.AnyAsync(a => a.EventType == AuthAuditEventType.MemberInviteCreated)).Should().BeFalse();
    }

    [Fact]
    public async Task CreateInviteAsync_ReturnsTokenAndUrl()
    {
        var result = (await _service.CreateInviteAsync(
            _tenantId,
            _creatorSubjectId,
            OwnerPermissions,
            [_followerRoleId], null, baseUrl: BaseUrl, maker: null)).Invite!;

        result.Token.Should().Be(FakeToken);
        result.InviteUrl.Should().Be($"{BaseUrl}/join?token={FakeToken}");
        result.CreatedByName.Should().Be("Creator User");
        result.Id.Should().NotBeEmpty();
        result.ExpiresAt.Should().Be(_time.GetUtcNow().UtcDateTime.AddDays(7));

        // Verify entity was persisted
        var entity = await _dbContext.MemberInvites.FirstOrDefaultAsync();
        entity.Should().NotBeNull();
        entity!.TokenHash.Should().Be(FakeTokenHash);
        entity.TenantId.Should().Be(_tenantId);
        entity.RoleIds.Should().Contain(_followerRoleId);
    }

    [Fact]
    public async Task CreateInviteAsync_RequiresAtLeastOneRoleOrPermission()
    {
        var act = () => _service.CreateInviteAsync(
            _tenantId,
            _creatorSubjectId,
            OwnerPermissions,
            [], null, baseUrl: BaseUrl, maker: null);

        await act.Should().ThrowAsync<InputRefusedException>()
            .WithMessage("*At least one role or direct permission*");
    }

    [Fact]
    public async Task CreateInviteAsync_WithDirectPermissions_Succeeds()
    {
        var result = (await _service.CreateInviteAsync(
            _tenantId,
            _creatorSubjectId,
            OwnerPermissions,
            [],
            null,
            directPermissions: [Scope.GlucoseRead], maker: null, baseUrl: BaseUrl)).Invite!;

        result.Token.Should().Be(FakeToken);

        var entity = await _dbContext.MemberInvites.FirstOrDefaultAsync();
        entity.Should().NotBeNull();
        entity!.DirectPermissions.Should().Contain(Scope.GlucoseRead);
    }

    [Fact]
    public async Task CreateInviteAsync_RejectsSuperuserFromNonSuperuserCreator()
    {
        var act = () => _service.CreateInviteAsync(
            _tenantId,
            _creatorSubjectId,
            [Scope.MembersInvite, Scope.MembersManage],
            [],
            null,
            directPermissions: [Scope.FullAccess], maker: null, baseUrl: BaseUrl);

        await act.Should().ThrowAsync<InputRefusedException>()
            .WithMessage("*Cannot grant '*'*");

        (await _dbContext.MemberInvites.AnyAsync()).Should().BeFalse();
    }

    [Fact]
    public async Task CreateInviteAsync_RejectsPermissionTheCreatorDoesNotHold()
    {
        var act = () => _service.CreateInviteAsync(
            _tenantId,
            _creatorSubjectId,
            [Scope.MembersInvite, Scope.GlucoseRead],
            [],
            null,
            directPermissions: [Scope.TreatmentsReadWrite], maker: null, baseUrl: BaseUrl);

        await act.Should().ThrowAsync<InputRefusedException>()
            .WithMessage("*treatments.readwrite*");
    }

    [Fact]
    public async Task CreateInviteAsync_RejectsUnknownPermission()
    {
        var act = () => _service.CreateInviteAsync(
            _tenantId,
            _creatorSubjectId,
            OwnerPermissions,
            [],
            null,
            directPermissions: ["glucose.destroy"], maker: null, baseUrl: BaseUrl);

        await act.Should().ThrowAsync<InputRefusedException>()
            .WithMessage("*not a known permission*");
    }

    [Fact]
    public async Task CreateInviteAsync_RejectsRoleCarryingPermissionsTheCreatorLacks()
    {
        // The follower role carries glucose.read; a creator holding only members.invite may not
        // hand it out even though the role ID is valid for the tenant.
        var act = () => _service.CreateInviteAsync(
            _tenantId,
            _creatorSubjectId,
            [Scope.MembersInvite],
            [_followerRoleId], null, baseUrl: BaseUrl, maker: null);

        await act.Should().ThrowAsync<InputRefusedException>()
            .WithMessage("*Cannot grant*");
    }

    /// <summary>
    /// The guarded claim itself, reached only when the cap is hit after the invite was read: the
    /// row is taken to its cap out of band while the tracked entity still shows the earlier count,
    /// so <c>IsExhausted</c> passes and the UPDATE is what refuses. This is the shape of two
    /// concurrent accepts, which the sequential case below never reaches.
    /// </summary>
    [Fact]
    public async Task AcceptInviteAsync_whenTheCapIsReachedAfterTheInviteWasRead_isRefused()
    {
        await _service.CreateInviteAsync(
            _tenantId,
            _creatorSubjectId,
            OwnerPermissions,
            [_followerRoleId],
            null,
            maxUses: 1, maker: null, baseUrl: BaseUrl);

        // The tracked entity keeps use_count = 0, so the in-memory checks pass and only the
        // guarded UPDATE can catch this.
        await _dbContext.Database.ExecuteSqlRawAsync(
            "UPDATE member_invites SET use_count = 1");

        var result = await _service.AcceptInviteAsync(FakeToken, _acceptorSubjectId, _tenantId);

        result.Success.Should().BeFalse();
        result.ErrorCode.Should().Be("exhausted");
        (await _dbContext.TenantMembers.AnyAsync(m => m.SubjectId == _acceptorSubjectId))
            .Should().BeFalse("a refused claim writes no membership");
    }

    /// <summary>
    /// Invite-complete accepts before the invitee has a session, so the scope names no caller: the
    /// invitee is the actor and the invite the cause.
    /// </summary>
    [Fact]
    public async Task AcceptInviteAsync_AuditsTheRoleThePermissionsAndTheLimitAsTheInviteesOwnAct()
    {
        await _service.CreateInviteAsync(
            _tenantId,
            _creatorSubjectId,
            OwnerPermissions,
            [_followerRoleId],
            null,
            directPermissions: [Scope.DevicesRead],
            maker: null,
            limitTo24Hours: true, baseUrl: BaseUrl);
        var inviteId = (await _dbContext.MemberInvites.AsNoTracking().SingleAsync()).Id;
        _dbContext.ActingAs(new TestAuditActor { AuthType = nameof(AuthType.None) });

        var result = await _service.AcceptInviteAsync(FakeToken, _acceptorSubjectId, _tenantId);

        result.Success.Should().BeTrue();
        var rows = await _dbContext.AuthAuditLog.AsNoTracking().Where(a => a.TargetSubjectId == _acceptorSubjectId).ToListAsync();
        rows.Should().OnlyContain(a => a.ActorSubjectId == _acceptorSubjectId && a.ActorCredential == null
            && a.TenantId == _tenantId);
        rows.Select(a => (a.EventType, a.DetailsJson)).Should().BeEquivalentTo(new[]
        {
            (AuthAuditEventType.MemberJoined, $$"""{"kind":"tenant","how":"invite","invite":"{{inviteId}}","by":"{{_creatorSubjectId}}"}"""),
            (AuthAuditEventType.RoleAssigned, $$"""{"role":"follower","kind":"tenant","invite":"{{inviteId}}"}"""),
            (AuthAuditEventType.RoleAssigned, $$"""{"permission":"devices.read","kind":"tenant","invite":"{{inviteId}}"}"""),
            (AuthAuditEventType.HistoryLimitChanged, $$"""{"history_limit":"24_hours","kind":"tenant","invite":"{{inviteId}}"}"""),
        });
    }

    /// <summary>
    /// The ordinary sequential case: a single-use invite is refused on its second acceptance.
    /// </summary>
    [Fact]
    public async Task AcceptInviteAsync_whenTheCapIsAlreadyReached_isRefused()
    {
        await _service.CreateInviteAsync(
            _tenantId,
            _creatorSubjectId,
            OwnerPermissions,
            [_followerRoleId],
            null,
            maxUses: 1, maker: null, baseUrl: BaseUrl);

        var first = await _service.AcceptInviteAsync(FakeToken, _acceptorSubjectId, _tenantId);
        first.Success.Should().BeTrue();

        var secondAcceptor = Guid.CreateVersion7();
        _dbContext.Subjects.Add(new SubjectEntity { Id = secondAcceptor, Name = "Second Acceptor" });
        await _dbContext.SaveChangesAsync();

        var second = await _service.AcceptInviteAsync(FakeToken, secondAcceptor, _tenantId);

        second.Success.Should().BeFalse();
        second.ErrorCode.Should().Be("exhausted");
        (await _dbContext.MemberInvites.AsNoTracking().FirstAsync()).UseCount.Should().Be(1);
        (await _dbContext.TenantMembers.AnyAsync(m => m.SubjectId == secondAcceptor)).Should().BeFalse();
    }

    /// <summary>
    /// The token is a bearer credential for tenant membership, so its lifetime is bounded rather
    /// than taken from the caller.
    /// </summary>
    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(3651)]
    public async Task CreateInviteAsync_withAnExpiryOutsideTheAllowedRange_isRefused(int expiresInDays)
    {
        var act = () => _service.CreateInviteAsync(
            _tenantId,
            _creatorSubjectId,
            OwnerPermissions,
            [_followerRoleId],
            null,
            expiresInDays: expiresInDays, maker: null, baseUrl: BaseUrl);

        await act.Should().ThrowAsync<InputRefusedException>();
    }

    [Fact]
    public async Task AcceptInviteAsync_ExpiredToken_ReturnsError()
    {
        await _service.CreateInviteAsync(
            _tenantId,
            _creatorSubjectId,
            OwnerPermissions,
            [_followerRoleId], null, baseUrl: BaseUrl, maker: null);

        var invite = await _dbContext.MemberInvites.FirstAsync();
        invite.ExpiresAt = _time.GetUtcNow().UtcDateTime.AddDays(-1);
        await _dbContext.SaveChangesAsync();

        var result = await _service.AcceptInviteAsync(FakeToken, _acceptorSubjectId, _tenantId);

        result.Success.Should().BeFalse();
        result.ErrorCode.Should().Be("expired");
    }

    [Theory]
    [InlineData(-1, false)]
    [InlineData(0, true)]
    [InlineData(1, true)]
    public async Task AcceptInviteAsync_IsRefusedFromTheExpiryInstantOnward(int secondsFromExpiry, bool expired)
    {
        var created = (await _service.CreateInviteAsync(
            _tenantId,
            _creatorSubjectId,
            OwnerPermissions,
            [_followerRoleId],
            null,
            expiresInDays: 7, maker: null, baseUrl: BaseUrl)).Invite!;
        _time.SetUtcNow(new DateTimeOffset(created.ExpiresAt, TimeSpan.Zero).AddSeconds(secondsFromExpiry));

        var result = await _service.AcceptInviteAsync(FakeToken, _acceptorSubjectId, _tenantId);

        result.Success.Should().Be(!expired);
        if (expired)
            result.ErrorCode.Should().Be("expired");
    }

    [Fact]
    public async Task GetInviteByTokenAsync_ReportsExpiryFromTheClock()
    {
        var created = (await _service.CreateInviteAsync(
            _tenantId, _creatorSubjectId, OwnerPermissions, [_followerRoleId], null, expiresInDays: 7, maker: null, baseUrl: BaseUrl)).Invite!;

        (await _service.GetInviteByTokenAsync(FakeToken, _tenantId))!.IsValid.Should().BeTrue();

        _time.SetUtcNow(new DateTimeOffset(created.ExpiresAt, TimeSpan.Zero));

        var info = await _service.GetInviteByTokenAsync(FakeToken, _tenantId);
        info!.IsExpired.Should().BeTrue();
        info.IsValid.Should().BeFalse();
    }

    [Fact]
    public async Task AcceptInviteAsync_RevokedToken_ReturnsError()
    {
        await _service.CreateInviteAsync(
            _tenantId,
            _creatorSubjectId,
            OwnerPermissions,
            [_followerRoleId], null, baseUrl: BaseUrl, maker: null);

        var invite = await _dbContext.MemberInvites.FirstAsync();
        invite.RevokedAt = _time.GetUtcNow().UtcDateTime;
        await _dbContext.SaveChangesAsync();

        var result = await _service.AcceptInviteAsync(FakeToken, _acceptorSubjectId, _tenantId);

        result.Success.Should().BeFalse();
        result.ErrorCode.Should().Be("revoked");
    }

    [Fact]
    public async Task AcceptInviteAsync_ExhaustedUses_ReturnsError()
    {
        await _service.CreateInviteAsync(
            _tenantId,
            _creatorSubjectId,
            OwnerPermissions,
            [_followerRoleId],
            null,
            maxUses: 1, maker: null, baseUrl: BaseUrl);

        var invite = await _dbContext.MemberInvites.FirstAsync();
        invite.UseCount = 1;
        await _dbContext.SaveChangesAsync();

        var result = await _service.AcceptInviteAsync(FakeToken, _acceptorSubjectId, _tenantId);

        result.Success.Should().BeFalse();
        result.ErrorCode.Should().Be("exhausted");
    }

    [Fact]
    public async Task AcceptInviteAsync_AlreadyMember_ReturnsError()
    {
        await _service.CreateInviteAsync(
            _tenantId,
            _creatorSubjectId,
            OwnerPermissions,
            [_followerRoleId], null, baseUrl: BaseUrl, maker: null);

        _dbContext.TenantMembers.Add(new TenantMemberEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = _tenantId,
            SubjectId = _acceptorSubjectId,
        });
        await _dbContext.SaveChangesAsync();

        var result = await _service.AcceptInviteAsync(FakeToken, _acceptorSubjectId, _tenantId);

        result.Success.Should().BeFalse();
        result.ErrorCode.Should().Be("already_member");
    }

    /// <summary>
    /// An invite is only ever presented on the tenant it was minted for — the join page, the
    /// anonymous passkey signup and the accept endpoint all run on the tenant host and pass the
    /// tenant they resolved. A token from another tenant must therefore read as unknown, not as an
    /// invite that happens to point elsewhere: honouring it would join the caller to a tenant they
    /// never visited, on a host that never resolved it.
    /// </summary>
    [Fact]
    public async Task AcceptInviteAsync_whenTheTokenBelongsToAnotherTenant_isRefusedAsUnknown()
    {
        await _service.CreateInviteAsync(
            _tenantId,
            _creatorSubjectId,
            OwnerPermissions,
            [_followerRoleId], null, baseUrl: BaseUrl, maker: null);

        var result = await _service.AcceptInviteAsync(
            FakeToken, _acceptorSubjectId, tenantId: Guid.CreateVersion7());

        result.Success.Should().BeFalse();
        result.ErrorCode.Should().Be("invalid_token");

        (await _dbContext.TenantMembers.AnyAsync(m => m.SubjectId == _acceptorSubjectId))
            .Should().BeFalse("a token from another tenant must not write a membership anywhere");
    }

    /// <summary>
    /// The same boundary on the read side. The invite info feeds the join page and the anonymous
    /// passkey signup, which mints a subject before anyone has proved anything.
    /// </summary>
    [Fact]
    public async Task GetInviteByTokenAsync_whenTheTokenBelongsToAnotherTenant_returnsNull()
    {
        await _service.CreateInviteAsync(
            _tenantId,
            _creatorSubjectId,
            OwnerPermissions,
            [_followerRoleId], null, baseUrl: BaseUrl, maker: null);

        (await _service.GetInviteByTokenAsync(FakeToken, Guid.CreateVersion7())).Should().BeNull();
        (await _service.GetInviteByTokenAsync(FakeToken, _tenantId)).Should().NotBeNull();
    }

    [Fact]
    public async Task GetInviteByTokenAsync_describesWhatAcceptingGrants()
    {
        await _service.CreateInviteAsync(
            _tenantId,
            _creatorSubjectId,
            OwnerPermissions,
            [_followerRoleId],
            null,
            directPermissions: [Scope.SleepRead], maker: null, baseUrl: BaseUrl);

        var info = await _service.GetInviteByTokenAsync(FakeToken, _tenantId);

        info!.TenantName.Should().Be("Test Tenant");
        info.CreatedByName.Should().Be("Creator User");
        info.RoleNames.Should().Equal("Follower");
        info.Permissions.Should().BeEquivalentTo([Scope.GlucoseRead, Scope.ReportsRead, Scope.SleepRead]);
    }

    /// <summary>
    /// Acceptance drops a deleted role, so describing it would promise access the invitee never gets.
    /// </summary>
    [Fact]
    public async Task GetInviteByTokenAsync_whenARoleWasDeleted_omitsItsNameAndPermissions()
    {
        await _service.CreateInviteAsync(
            _tenantId,
            _creatorSubjectId,
            OwnerPermissions,
            [_followerRoleId],
            null,
            directPermissions: [Scope.SleepRead], maker: null, baseUrl: BaseUrl);

        _dbContext.TenantRoles.Remove(await _dbContext.TenantRoles.SingleAsync(r => r.Id == _followerRoleId));
        await _dbContext.SaveChangesAsync();

        var info = await _service.GetInviteByTokenAsync(FakeToken, _tenantId);

        info!.RoleNames.Should().BeEmpty();
        info.Permissions.Should().Equal(Scope.SleepRead);
    }

    [Fact]
    public async Task GetInvitesForTenantAsync_describesEachInvitesRoles()
    {
        await _service.CreateInviteAsync(
            _tenantId,
            _creatorSubjectId,
            OwnerPermissions,
            [_followerRoleId], null, baseUrl: BaseUrl, maker: null);

        var invites = await _service.GetInvitesForTenantAsync(_tenantId);

        invites.Should().ContainSingle().Which.RoleNames.Should().Equal("Follower");
    }

    /// <summary>
    /// The other half of the tenant bound: on the invite's own tenant the acceptance still lands.
    /// </summary>
    [Fact]
    public async Task AcceptInviteAsync_onTheInvitesOwnTenant_addsTheMemberAndCountsTheUse()
    {
        await _service.CreateInviteAsync(
            _tenantId,
            _creatorSubjectId,
            OwnerPermissions,
            [_followerRoleId], null, baseUrl: BaseUrl, maker: null);


        var result = await _service.AcceptInviteAsync(FakeToken, _acceptorSubjectId, _tenantId);

        result.Success.Should().BeTrue();
        result.MembershipId.Should().NotBeNull();

        var invite = await _dbContext.MemberInvites.AsNoTracking().FirstAsync();
        invite.UseCount.Should().Be(1);
        var member = await _dbContext.TenantMembers.AsNoTracking()
            .Include(m => m.MemberRoles)
            .SingleAsync(m => m.SubjectId == _acceptorSubjectId);
        member.Id.Should().Be(result.MembershipId!.Value);
        member.CreatedFromInviteId.Should().Be(invite.Id);
        member.MemberRoles.Select(r => r.TenantRoleId).Should().Equal(_followerRoleId);
    }

    /// <summary>
    /// The use and the membership commit together: a membership the database refuses gives the use
    /// back, so a single-use invite is not burned by an accept that joined no one.
    /// </summary>
    [Fact]
    public async Task AcceptInviteAsync_whenTheMembershipCannotBeWritten_leavesTheUseUnclaimed()
    {
        await _service.CreateInviteAsync(
            _tenantId,
            _creatorSubjectId,
            OwnerPermissions,
            [_followerRoleId],
            null,
            maxUses: 1, maker: null, baseUrl: BaseUrl);
        await _dbContext.Database.ExecuteSqlRawAsync(
            "CREATE TRIGGER refuse_members BEFORE INSERT ON tenant_members BEGIN SELECT RAISE(ABORT, 'refused'); END;");

        var act = () => _service.AcceptInviteAsync(FakeToken, _acceptorSubjectId, _tenantId);

        await act.Should().ThrowAsync<DbUpdateException>();
        (await _dbContext.MemberInvites.AsNoTracking().SingleAsync()).UseCount.Should().Be(0);
        (await _dbContext.TenantMembers.AnyAsync(m => m.SubjectId == _acceptorSubjectId)).Should().BeFalse();

        await _dbContext.Database.ExecuteSqlRawAsync("DROP TRIGGER refuse_members;");
        var retry = await _service.AcceptInviteAsync(FakeToken, _acceptorSubjectId, _tenantId);

        retry.Success.Should().BeTrue("the single use is still there for the next accept");
    }

    [Fact]
    public async Task AcceptInviteAsync_byAnAccountThatNoLongerExists_isRefusedAndLeavesTheUseUnclaimed()
    {
        await _service.CreateInviteAsync(_tenantId, _creatorSubjectId, OwnerPermissions, [_followerRoleId], null, maxUses: 1, maker: null, baseUrl: BaseUrl);
        var gone = Guid.CreateVersion7();

        var result = await _service.AcceptInviteAsync(FakeToken, gone, _tenantId);

        result.Should().Match<AcceptMemberInviteResult>(r => !r.Success && r.ErrorCode == "not_found");
        (await _dbContext.MemberInvites.AsNoTracking().SingleAsync()).UseCount.Should().Be(0);
        (await _dbContext.TenantMembers.AnyAsync(m => m.SubjectId == gone)).Should().BeFalse();
    }

    /// <summary>
    /// The tenant bound each call site writes by hand is now also a global query filter, so a
    /// query that forgets it still cannot reach another tenant's invite. SQLite enforces no
    /// PostgreSQL policy, so this pins the EF filter only; that the database refuses the same read
    /// is covered by the RLS integration tests, which assert every <c>ITenantScoped</c> table has
    /// RLS enabled, forced and policied.
    /// </summary>
    [Fact]
    public async Task MemberInvites_ofAnotherTenant_areNotReachableWithoutATenantPredicate()
    {
        var otherTenantId = Guid.CreateVersion7();
        _dbContext.Tenants.Add(new TenantEntity
        {
            Id = otherTenantId,
            Slug = "other",
            DisplayName = "Other Tenant",
        });
        _dbContext.MemberInvites.Add(new MemberInviteEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = otherTenantId,
            CreatedBySubjectId = _creatorSubjectId,
            TokenHash = "hash-minted-for-the-other-tenant",
            RoleIds = [],
            DirectPermissions = [Scope.GlucoseRead],
            ExpiresAt = _time.GetUtcNow().UtcDateTime.AddDays(7),
        });
        await _dbContext.SaveChangesAsync();

        // No tenant predicate: the filter is the only thing bounding this read.
        (await _dbContext.MemberInvites.ToListAsync()).Should().BeEmpty();

        (await _dbContext.MemberInvites.IgnoreQueryFilters().ToListAsync())
            .Should().ContainSingle("the row is present — it is the tenant filter that hides it");
    }

    [Fact]
    public async Task RevokeInviteAsync_SetsRevokedAt()
    {
        var createResult = (await _service.CreateInviteAsync(
            _tenantId,
            _creatorSubjectId,
            OwnerPermissions,
            [_followerRoleId], null, baseUrl: BaseUrl, maker: null)).Invite!;

        var result = await _service.RevokeInviteAsync(createResult.Id, _tenantId);

        result.Should().BeTrue();

        var invite = await _dbContext.MemberInvites.FirstAsync();
        invite.RevokedAt.Should().NotBeNull();
    }
}
