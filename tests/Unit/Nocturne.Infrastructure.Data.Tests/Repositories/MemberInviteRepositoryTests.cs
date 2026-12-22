using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.Identity;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;

namespace Nocturne.Infrastructure.Data.Tests.Repositories;

/// <summary>
/// <see cref="MemberInviteRepository"/> over SQLite, which runs the conditional update the use claim
/// is made of: a single-use invite admits one accept, a lookup is bounded by the tenant named, and a
/// revoke reports what it found.
/// </summary>
public class MemberInviteRepositoryTests : IDisposable
{
    private static readonly DateTime Now = new(2026, 10, 31, 9, 0, 0, DateTimeKind.Utc);

    private readonly Guid _tenant = Guid.CreateVersion7();
    private readonly Guid _otherTenant = Guid.CreateVersion7();
    private readonly Guid _owner = Guid.CreateVersion7();
    private readonly SqliteTestDatabase _db;

    public MemberInviteRepositoryTests()
    {
        _db = TestDbContextFactory.CreateSqliteWithTenant(_tenant).SeedTenant(_otherTenant, "other");
        using var db = _db.CreateContext();
        db.Subjects.Add(new SubjectEntity { Id = _owner, Name = "Owner" });
        db.TenantMembers.Add(new TenantMemberEntity { Id = Guid.CreateVersion7(), TenantId = _tenant, SubjectId = _owner });
        db.SaveChanges();
    }

    public void Dispose() => _db.Dispose();

    private MemberInviteRepository Repository() => new(new TestNocturneDbContextFactory(_db.CreateContext(_tenant)));

    private NewMemberInvite Invite(string hash, int? maxUses = 1, DateTime? expiresAt = null) =>
        new(_tenant, _owner, hash, [Guid.CreateVersion7()], ["glucose.read"], "Family", LimitTo24Hours: true,
            expiresAt ?? Now.AddDays(7), maxUses, Now, null);

    [Fact]
    public async Task AnInviteEndsWithItsOwnMakersAccess()
    {
        var maker = Guid.CreateVersion7();
        await using (var db = _db.CreateContext())
        {
            db.Subjects.Add(new SubjectEntity { Id = maker, Name = "Maker" });
            db.TenantMembers.Add(new TenantMemberEntity
            {
                Id = Guid.CreateVersion7(),
                TenantId = _tenant,
                SubjectId = maker,
                AccessEndsAt = Now.AddDays(3),
            });
            await db.SaveChangesAsync();
        }

        (await Repository().CreateAsync(Invite("hash") with { CreatedBySubjectId = maker }, maker: null, CancellationToken.None)).Refusal.Should().BeNull();

        (await Repository().FindByTokenHashAsync("hash", _tenant, CancellationToken.None))!.AccessEndsAt.Should().Be(Now.AddDays(3));
    }

    [Fact]
    public async Task AnInviteThatGivesTheOwnerRoleIsStoredOnlyWhenItsAccessDoesNotEnd()
    {
        var role = Guid.CreateVersion7();
        await using (var db = _db.CreateContext())
        {
            db.TenantRoles.Add(new TenantRoleEntity
            {
                Id = role,
                TenantId = _tenant,
                Name = "Owner",
                Slug = RoleSeeds.Owner,
                Permissions = [Scope.FullAccess],
                IsSystem = true,
            });
            await db.SaveChangesAsync();
        }

        (await Repository().CreateAsync(Invite("ends") with { RoleIds = [role], AccessEndsAt = Now.AddDays(1) }, maker: null, CancellationToken.None))
            .Should().Be(new MemberInviteCreation(null, MemberInviteCreationRefusal.OwnerAccessEnds));
        (await Repository().CreateAsync(Invite("stays") with { RoleIds = [role] }, maker: null, CancellationToken.None)).Refusal.Should().BeNull();

        (await Repository().GetForTenantAsync(_tenant, CancellationToken.None)).Should().ContainSingle().Which.AccessEndsAt.Should().BeNull();
    }

    [Fact]
    public async Task ASingleUseInviteIsClaimedOnce()
    {
        var repo = Repository();
        var id = (await repo.CreateAsync(Invite("hash"), maker: null, CancellationToken.None)).Id!.Value;

        (await repo.TryClaimUseAsync(id, Now, CancellationToken.None)).Should().Be(MemberInviteClaim.Claimed);
        (await repo.TryClaimUseAsync(id, Now, CancellationToken.None)).Should().Be(MemberInviteClaim.Exhausted);

        var stored = await repo.FindByTokenHashAsync("hash", _tenant, CancellationToken.None);
        stored!.UseCount.Should().Be(1);
        stored.IsExhausted.Should().BeTrue();
        stored.IsValidAt(Now).Should().BeFalse();
        stored.TenantDisplayName.Should().BeEmpty("the seeded tenant carries no display name");
        stored.CreatedByName.Should().Be("Owner");
        stored.Uses.Should().BeEmpty("the token lookup does not read who joined");
    }

    [Fact]
    public async Task ARevokedInviteIsNotClaimed()
    {
        var repo = Repository();
        var id = (await repo.CreateAsync(Invite("hash", maxUses: null), maker: null, CancellationToken.None)).Id!.Value;
        await repo.RevokeAsync(id, _tenant, Now, CancellationToken.None);

        (await repo.TryClaimUseAsync(id, Now, CancellationToken.None)).Should().Be(MemberInviteClaim.Revoked);
    }

    [Fact]
    public async Task AnInviteWhoseMakerHoldsNoLiveMembershipIsNotClaimed()
    {
        var repo = Repository();
        var id = (await repo.CreateAsync(Invite("hash", maxUses: null), maker: null, CancellationToken.None)).Id!.Value;
        await using (var db = _db.CreateContext())
        {
            var membership = await db.TenantMembers.SingleAsync(m => m.SubjectId == _owner);
            membership.AccessEndsAt = Now;
            await db.SaveChangesAsync();
        }

        (await repo.TryClaimUseAsync(id, Now.AddTicks(-1), CancellationToken.None)).Should().Be(MemberInviteClaim.Claimed);
        (await repo.TryClaimUseAsync(id, Now, CancellationToken.None)).Should().Be(MemberInviteClaim.Revoked);
    }

    [Fact]
    public async Task ATokenIsMatchedOnTheTenantNamed()
    {
        var repo = Repository();
        await repo.CreateAsync(Invite("hash", maxUses: null), maker: null, CancellationToken.None);

        (await repo.FindByTokenHashAsync("hash", _tenant, CancellationToken.None)).Should().NotBeNull();
        (await repo.FindByTokenHashAsync("hash", _otherTenant, CancellationToken.None)).Should().BeNull();
        (await repo.FindByTokenHashAsync("missing", _tenant, CancellationToken.None)).Should().BeNull();
    }

    [Fact]
    public async Task ARevokeReportsWhatItFoundAndTheSharingTestSeesWhatCounts()
    {
        var repo = Repository();
        var id = (await repo.CreateAsync(Invite("hash"), maker: null, CancellationToken.None)).Id!.Value;
        (await repo.AnyUsedOrLiveAsync(Now, CancellationToken.None)).Should().BeTrue();

        (await repo.RevokeAsync(id, _otherTenant, Now, CancellationToken.None)).Should().Be(MemberInviteRevocation.NotFound);
        (await repo.RevokeAsync(id, _tenant, Now, CancellationToken.None)).Should().Be(MemberInviteRevocation.Revoked);
        (await repo.RevokeAsync(id, _tenant, Now.AddHours(1), CancellationToken.None)).Should().Be(MemberInviteRevocation.AlreadyRevoked);

        var invites = await repo.GetForTenantAsync(_tenant, CancellationToken.None);
        invites.Should().ContainSingle().Which.RevokedAt.Should().Be(Now);
        (await repo.AnyUsedOrLiveAsync(Now, CancellationToken.None)).Should().BeFalse("a revoked, unused invite never counted");

        await repo.CreateAsync(Invite("expired", maxUses: null, expiresAt: Now), maker: null, CancellationToken.None);
        (await repo.AnyUsedOrLiveAsync(Now, CancellationToken.None)).Should().BeFalse("the expiry instant itself is expired");
        (await repo.AnyUsedOrLiveAsync(Now.AddTicks(-1), CancellationToken.None)).Should().BeTrue();
    }

    [Fact]
    public async Task AnUnusedInviteCountsAsLiveOnlyWhileItsMakerIsAMemberInForce()
    {
        var repo = Repository();
        await repo.CreateAsync(Invite("hash", maxUses: null), maker: null, CancellationToken.None);
        await using (var db = _db.CreateContext())
        {
            var membership = await db.TenantMembers.SingleAsync(m => m.SubjectId == _owner);
            membership.AccessEndsAt = Now;
            await db.SaveChangesAsync();
        }

        (await repo.AnyUsedOrLiveAsync(Now.AddTicks(-1), CancellationToken.None)).Should().BeTrue();
        (await repo.AnyUsedOrLiveAsync(Now, CancellationToken.None)).Should().BeFalse("its maker's access has ended");
    }
}
