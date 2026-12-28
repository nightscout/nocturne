using Nocturne.Core.Contracts.Auth;
using Nocturne.Core.Contracts.Identity;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.Identity;
using Nocturne.Tests.Shared.Infrastructure;
using Npgsql;

namespace Nocturne.Infrastructure.Data.Tests.Repositories;

/// <summary>
/// <see cref="MemberInviteRepository.CreateAsync"/> on PostgreSQL under the runtime role, where its locks and its
/// commit are real: it waits for a removal of the maker that is under way, and a commit that landed but reported
/// failure stores one invite. An invite made and one revoked each leave one audit row, in the commit that writes them.
/// </summary>
[Trait("Category", "Integration")]
public class MemberInviteRepositoryPostgresTests(MemberInviteRepositoryPostgresTests.Database database)
    : IClassFixture<MemberInviteRepositoryPostgresTests.Database>
{
    private static readonly CancellationToken Ct = CancellationToken.None;
    private static readonly DateTime Now = new(2026, 12, 12, 9, 0, 0, DateTimeKind.Utc);

    public sealed class Database() : MigratedDatabase("member_invite_repository");

    private sealed record Seeded(Guid Tenant, Guid Maker);

    private SuppliedContextFactory Contexts(Guid tenant, IInterceptor? interceptor = null) =>
        new(() => TestContexts.Context(
            database.AppConnectionString, tenant, interceptor is null ? null : [interceptor],
            o => o.ExecutionStrategy(d => new RetryOnTransientFault(d))));

    private TenantMembershipRepository Members(Guid tenant) => new(Contexts(tenant), AccountLinkRoutes.Off);

    private async Task<Seeded> SeedAsync(string slug)
    {
        var tenant = Guid.NewGuid();
        await using (var conn = new NpgsqlConnection(database.MigratorConnectionString))
        {
            await conn.OpenAsync();
            await conn.SeedTenantAsync(tenant, $"{slug}-{tenant:N}", "member-invite-repository");
        }

        var maker = await new SubjectRepository(Contexts(tenant), AccountLinkRoutes.Off, time: TimeProvider.System)
            .CreateAsync(new NewSubject($"{slug}-maker"), Ct);
        (await Members(tenant).AddMemberAsync(new NewTenantMember(tenant, maker, []) { How = MembershipJoinHow.Direct, By = null }, Ct))
            .Should().BeTrue();
        return new Seeded(tenant, maker);
    }

    private static NewMemberInvite Invite(Seeded s) => new(
        s.Tenant, s.Maker, Guid.NewGuid().ToString("N"), [], [Scope.GlucoseRead], null, false, Now.AddDays(7), null, Now, null);

    private async Task<IEnumerable<Guid>> StoredAsync(Seeded s) =>
        (await new MemberInviteRepository(Contexts(s.Tenant)).GetForTenantAsync(s.Tenant, Ct)).Select(i => i.Id);

    [Fact]
    public async Task ACreationWaitsForARemovalOfItsMakerAndThenStoresNothing()
    {
        var s = await SeedAsync("removal");
        var memberId = (await Members(s.Tenant).FindMemberAsync(s.Tenant, s.Maker, Ct))!.Id;
        Task<MemberInviteCreation>? creation = null;
        var hook = new BeforeStatement(
            BeforeStatement.WriteOf("tenant_members"), 1,
            async () =>
            {
                creation = Task.Run(() => new MemberInviteRepository(Contexts(s.Tenant)).CreateAsync(Invite(s), maker: null, Ct));
                await Task.WhenAny(creation, PostgresLockWaits.UntilBlockedAsync(database.AppConnectionString, creation));
            },
            readers: true);

        (await OwnerGuardedWrites.RemoveMemberUnlessLastOwnerAsync(
                Contexts(s.Tenant, hook), AccountLinkRoutes.Off, s.Tenant, memberId, MembershipEndHow.Removed, Now, Ct))
            .Outcome.Should().Be(OwnerGuardedChange.Changed);

        (await creation!.WaitAsync(Eventually.DefaultPatience)).Should().Be(
            new MemberInviteCreation(null, MemberInviteCreationRefusal.MakerNotInForce));
        (await StoredAsync(s)).Should().BeEmpty();
    }

    [Theory]
    [InlineData(TransactionFault.AfterCommit)]
    [InlineData(TransactionFault.BeforeCommit)]
    public async Task ACreationWhoseCommitReportsFailureStoresTheOneInviteItReturns(TransactionFault at)
    {
        var s = await SeedAsync("lost-commit");
        await new MemberInviteRepository(Contexts(s.Tenant)).CreateAsync(Invite(s), maker: null, Ct);
        var earlier = (await StoredAsync(s)).Single();
        var fault = new FirstTransactionFault(at);

        var created = await new MemberInviteRepository(Contexts(s.Tenant, fault)).CreateAsync(Invite(s), maker: null, Ct);

        fault.Fired.Should().BeTrue();
        (await StoredAsync(s)).Should().BeEquivalentTo([earlier, created.Id!.Value]);
        (await AuditAsync(s, AuthAuditEventType.MemberInviteCreated)).Select(r => r.Invite).Should().BeEquivalentTo([earlier, created.Id.Value]);
    }

    private sealed record InviteRow(Guid Invite, string? Kind, Guid? Target, Guid? Actor);

    private async Task<List<InviteRow>> AuditAsync(Seeded s, string eventType)
    {
        await using var db = TestContexts.Context(database.AppConnectionString, Guid.Empty);
        return (await db.AuthAuditLog.AsNoTracking().Where(a => a.TenantId == s.Tenant && a.EventType == eventType).ToListAsync(Ct))
            .Select(a =>
            {
                using var details = JsonDocument.Parse(a.DetailsJson!);
                return new InviteRow(
                    details.RootElement.GetProperty("invite").GetGuid(), details.RootElement.GetProperty("kind").GetString(),
                    a.TargetSubjectId, a.ActorSubjectId);
            })
            .ToList();
    }

    private MemberInviteRepository ActingAs(Seeded s, Guid actor) => new(new SuppliedContextFactory(() =>
        TestContexts.Context(database.AppConnectionString, s.Tenant).ActingAs(new TestAuditActor { SubjectId = actor })));

    [Fact]
    public async Task AnInviteMadeAndThenRevokedBySomeoneElseLeavesARowForEachNamingWhoDidIt()
    {
        var s = await SeedAsync("audited");
        var owner = Guid.CreateVersion7();

        var invite = (await ActingAs(s, s.Maker).CreateAsync(Invite(s), maker: null, Ct)).Id!.Value;
        (await ActingAs(s, owner).RevokeAsync(invite, s.Tenant, Now, Ct)).Should().Be(MemberInviteRevocation.Revoked);
        (await ActingAs(s, owner).RevokeAsync(invite, s.Tenant, Now, Ct)).Should().Be(MemberInviteRevocation.AlreadyRevoked);
        (await ActingAs(s, owner).RevokeAsync(Guid.CreateVersion7(), s.Tenant, Now, Ct)).Should().Be(MemberInviteRevocation.NotFound);

        (await AuditAsync(s, AuthAuditEventType.MemberInviteCreated)).Should().Equal(new InviteRow(invite, "tenant", s.Maker, s.Maker));
        (await AuditAsync(s, AuthAuditEventType.MemberInviteRevoked)).Should().Equal(new InviteRow(invite, "tenant", s.Maker, owner));
    }

    [Fact]
    public async Task ARefusedCreationLeavesNoRow()
    {
        var s = await SeedAsync("refused");

        (await new MemberInviteRepository(Contexts(s.Tenant)).CreateAsync(
                Invite(s) with { CreatedBySubjectId = Guid.CreateVersion7() }, maker: null, Ct)).Id.Should().BeNull();

        (await AuditAsync(s, AuthAuditEventType.MemberInviteCreated)).Should().BeEmpty();
    }

    [Theory]
    [InlineData(TransactionFault.AfterCommit)]
    [InlineData(TransactionFault.BeforeCommit)]
    public async Task ARevocationWhoseCommitReportsFailureIsRevokedWithOneRow(TransactionFault at)
    {
        var s = await SeedAsync("lost-revoke");
        var invite = (await new MemberInviteRepository(Contexts(s.Tenant)).CreateAsync(Invite(s), maker: null, Ct)).Id!.Value;
        var fault = new FirstTransactionFault(at);

        (await new MemberInviteRepository(Contexts(s.Tenant, fault)).RevokeAsync(invite, s.Tenant, Now, Ct))
            .Should().Be(MemberInviteRevocation.Revoked);

        fault.Fired.Should().BeTrue();
        (await AuditAsync(s, AuthAuditEventType.MemberInviteRevoked)).Should().ContainSingle();
    }

    [Fact]
    public async Task OfTwoRevocationsAtOnceOneIsStoredAndAudited()
    {
        var s = await SeedAsync("racing-revoke");
        var invite = (await new MemberInviteRepository(Contexts(s.Tenant)).CreateAsync(Invite(s), maker: null, Ct)).Id!.Value;
        Task<MemberInviteRevocation>? second = null;
        var beforeTheWrite = new BeforeStatement(
            BeforeStatement.WriteOf("member_invites"), 1,
            async () =>
            {
                second = Task.Run(() => new MemberInviteRepository(Contexts(s.Tenant)).RevokeAsync(invite, s.Tenant, Now.AddHours(1), Ct));
                await Task.WhenAny(second, PostgresLockWaits.UntilBlockedAsync(database.AppConnectionString, second));
            },
            readers: true);

        var first = await new MemberInviteRepository(Contexts(s.Tenant, beforeTheWrite)).RevokeAsync(invite, s.Tenant, Now, Ct);

        first.Should().Be(MemberInviteRevocation.Revoked);
        (await second!).Should().Be(MemberInviteRevocation.AlreadyRevoked);
        (await AuditAsync(s, AuthAuditEventType.MemberInviteRevoked)).Should().ContainSingle();
    }
}
