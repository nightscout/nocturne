using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Nocturne.API.Multitenancy;
using Nocturne.API.Services.Auth;
using Nocturne.API.Services.Identity;
using Nocturne.Connectors.Core.Utilities;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.Identity;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Tests.Shared.Infrastructure;
using Npgsql;

namespace Nocturne.API.Tests.Services.Identity;

/// <summary>
/// An invite enrolment stores its username on the membership it makes, on PostgreSQL under the
/// runtime role, so two enrolments to one tenant cannot join under the same username: the second is
/// refused by the check, or by the unique index when it loses the race, and joins no one.
/// </summary>
[Trait("Category", "Integration")]
public class MemberInviteEnrolmentUsernamePostgresTests(MemberInviteEnrolmentUsernamePostgresTests.Database database)
    : IClassFixture<MemberInviteEnrolmentUsernamePostgresTests.Database>
{
    private static readonly DateTimeOffset Now = new(2026, 12, 12, 9, 0, 0, TimeSpan.Zero);
    private static readonly CancellationToken Ct = CancellationToken.None;

    public sealed class Database() : MigratedDatabase("invite_enrolment_username");

    private sealed record Seeded(Guid Tenant, Guid First, Guid Second, string Token);

    /// <summary>A members repository whose username check never sees a holder: the race the index decides.</summary>
    private sealed class BlindUsernameCheck(SuppliedContextFactory contexts)
        : TenantMembershipRepository(contexts, AccountLinkRoutes.Off)
    {
        public override Task<bool> MemberHoldsUsernameAsync(
            Guid tenantId, string username, CancellationToken ct, Guid? exceptSubjectId = null) =>
            Task.FromResult(false);
    }

    private SuppliedContextFactory Contexts(Guid tenant) => new(() =>
    {
        var context = TestContexts.Context(database.AppConnectionString);
        context.TenantId = tenant;
        return context;
    });

    private async Task<Seeded> SeedAsync(string slug)
    {
        var tenant = Guid.NewGuid();
        await using (var conn = new NpgsqlConnection(database.MigratorConnectionString))
        {
            await conn.OpenAsync();
            await conn.SeedTenantAsync(tenant, $"{slug}-{tenant:N}", "invite-enrolment-username-test");
        }

        var contexts = Contexts(tenant);
        var members = new TenantMembershipRepository(contexts, AccountLinkRoutes.Off);
        await members.SeedRolesAsync(tenant, Ct);
        var owner = (await members.FindRoleIdBySlugAsync(tenant, RoleSeeds.Owner, Ct))!.Value;
        var caretaker = (await members.FindRoleIdBySlugAsync(tenant, RoleSeeds.Caretaker, Ct))!.Value;
        var subjects = new SubjectRepository(contexts, AccountLinkRoutes.Off);
        var maker = await subjects.CreateAsync(new NewSubject($"{slug}-owner"), Ct);
        (await members.AddMemberAsync(
            new NewTenantMember(tenant, maker, [owner]) { How = MembershipJoinHow.Direct, By = null }, Ct)).Should().BeTrue();

        var token = $"token-{Guid.NewGuid():N}";
        await new MemberInviteRepository(contexts).CreateAsync(
            new NewMemberInvite(
                tenant, maker, HashUtils.Sha256Hex(token), [caretaker], null, null, false,
                Now.UtcDateTime.AddDays(7), null, Now.UtcDateTime, null),
            Ct);

        return new Seeded(
            tenant,
            await subjects.CreateAsync(new NewSubject($"{slug}-first"), Ct),
            await subjects.CreateAsync(new NewSubject($"{slug}-second"), Ct),
            token);
    }

    private static MemberInviteService InviteService(SuppliedContextFactory contexts, ITenantMembershipRepository members) => new(
        members,
        new MemberInviteRepository(contexts),
        new SubjectRepository(contexts, AccountLinkRoutes.Off),
        contexts,
        Mock.Of<IJwtService>(),
        Mock.Of<ITenantRoleService>(),
        Options.Create(new BaseDomainOptions { BaseDomain = "nocturne.example" }),
        new FakeTimeProvider(Now),
        NullLogger<MemberInviteService>.Instance,
        AccountLinkRoutes.Off,
        new GrantRevocationService(new GuestSessionCacheService(new MemoryCache(new MemoryCacheOptions())), new MemoryCache(new MemoryCacheOptions())),
        InertTeamStaff.Announcer());

    private MemberInviteService Service(Seeded s) =>
        InviteService(Contexts(s.Tenant), new TenantMembershipRepository(Contexts(s.Tenant), AccountLinkRoutes.Off));

    private MemberInviteService ServiceBlindToUsernames(Seeded s) =>
        InviteService(Contexts(s.Tenant), new BlindUsernameCheck(Contexts(s.Tenant)));

    private async Task<string?> MembershipUsernameAsync(Seeded s, Guid subject) =>
        (await new TenantMembershipRepository(Contexts(s.Tenant), AccountLinkRoutes.Off)
            .FindMemberAsync(s.Tenant, subject, Ct))?.Username;

    private async Task<bool> IsMemberAsync(Seeded s, Guid subject) =>
        await new TenantMembershipRepository(Contexts(s.Tenant), AccountLinkRoutes.Off)
            .FindMemberAsync(s.Tenant, subject, Ct) is not null;

    private async Task<int> UseCountAsync(Seeded s) =>
        (await Service(s).GetInviteByTokenAsync(s.Token, s.Tenant))!.UseCount;

    [Fact]
    public async Task AnEnrolmentStoresItsUsernameOnTheMembership()
    {
        var s = await SeedAsync("stores");

        (await Service(s).AcceptEnrolmentAsync(s.Token, s.First, s.Tenant, "sam")).Success.Should().BeTrue();

        (await MembershipUsernameAsync(s, s.First)).Should().Be("sam");
    }

    [Fact]
    public async Task TwoEnrolmentsChoosingOneUsername_RefuseTheSecondAndJoinNoOne()
    {
        var s = await SeedAsync("check");
        (await Service(s).AcceptEnrolmentAsync(s.Token, s.First, s.Tenant, "sam")).Success.Should().BeTrue();

        var second = await Service(s).AcceptEnrolmentAsync(s.Token, s.Second, s.Tenant, "sam");

        second.ErrorCode.Should().Be(AcceptMemberInviteResult.UsernameTakenCode);
        second.ErrorDescription.Should().Be(UsernameRules.TakenMessage);
        (await IsMemberAsync(s, s.Second)).Should().BeFalse();
        (await UseCountAsync(s)).Should().Be(1, "the refused enrolment took no use of the invite");
    }

    [Fact]
    public async Task AnEnrolmentThatLosesTheRaceAtTheUniqueIndex_IsRefusedAsTakenAndJoinsNoOne()
    {
        var s = await SeedAsync("race");
        (await Service(s).AcceptEnrolmentAsync(s.Token, s.First, s.Tenant, "sam")).Success.Should().BeTrue();

        var second = await ServiceBlindToUsernames(s).AcceptEnrolmentAsync(s.Token, s.Second, s.Tenant, "sam");

        second.ErrorCode.Should().Be(AcceptMemberInviteResult.UsernameTakenCode, "the index refuses it, not the answer an existing member gets");
        second.ErrorDescription.Should().Be(UsernameRules.TakenMessage);
        (await IsMemberAsync(s, s.Second)).Should().BeFalse();
        (await UseCountAsync(s)).Should().Be(1, "the use the refused enrolment claimed is given back with its membership");
    }

    /// <summary>
    /// A member who joined before enrolments stored a username has it on the subject alone, which
    /// is where sign-in reads it, so it is taken all the same.
    /// </summary>
    [Fact]
    public async Task AnEnrolmentChoosingTheUsernameOfAMemberWhoseSubjectHoldsIt_IsRefusedAndJoinsNoOne()
    {
        var s = await SeedAsync("subject-holder");
        var contexts = Contexts(s.Tenant);
        var members = new TenantMembershipRepository(contexts, AccountLinkRoutes.Off);
        var holder = await new SubjectRepository(contexts, AccountLinkRoutes.Off)
            .CreateAsync(new NewSubject("subject-holder", Username: "sam"), Ct);
        var caretaker = (await members.FindRoleIdBySlugAsync(s.Tenant, RoleSeeds.Caretaker, Ct))!.Value;
        (await members.AddMemberAsync(
            new NewTenantMember(s.Tenant, holder, [caretaker]) { How = MembershipJoinHow.Direct, By = null }, Ct)).Should().BeTrue();
        (await MembershipUsernameAsync(s, holder)).Should().BeNull();

        var refused = await Service(s).AcceptEnrolmentAsync(s.Token, s.First, s.Tenant, "sam");

        refused.ErrorCode.Should().Be(AcceptMemberInviteResult.UsernameTakenCode);
        (await IsMemberAsync(s, s.First)).Should().BeFalse();
        (await UseCountAsync(s)).Should().Be(0);
        (await members.MemberHoldsUsernameAsync(s.Tenant, "sam", Ct)).Should().BeTrue();
        (await members.MemberHoldsUsernameAsync(s.Tenant, "alex", Ct)).Should().BeFalse();

        var other = await SeedAsync("other-tenant");
        (await Service(other).AcceptEnrolmentAsync(other.Token, other.First, other.Tenant, "ada")).Success.Should().BeTrue();
        (await new TenantMembershipRepository(Contexts(other.Tenant), AccountLinkRoutes.Off)
            .MemberHoldsUsernameAsync(other.Tenant, "ada", Ct)).Should().BeTrue();
        (await members.MemberHoldsUsernameAsync(s.Tenant, "ada", Ct)).Should().BeFalse("another tenant's member does not hold it here");
    }

    [Fact]
    public async Task TheExceptedSubjectsRowsDoNotCountOnEitherSide_AnotherSubjectsDo()
    {
        var s = await SeedAsync("except");
        var contexts = Contexts(s.Tenant);
        var members = new TenantMembershipRepository(contexts, AccountLinkRoutes.Off);
        var subjects = new SubjectRepository(contexts, AccountLinkRoutes.Off);
        var caretaker = (await members.FindRoleIdBySlugAsync(s.Tenant, RoleSeeds.Caretaker, Ct))!.Value;
        var onSubject = await subjects.CreateAsync(new NewSubject("on-subject", Username: "sam"), Ct);
        var onMembership = await subjects.CreateAsync(new NewSubject("on-membership"), Ct);
        foreach (var id in new[] { onSubject, onMembership })
            (await members.AddMemberAsync(
                new NewTenantMember(s.Tenant, id, [caretaker]) { How = MembershipJoinHow.Direct, By = null }, Ct)).Should().BeTrue();
        await members.SetUsernameAsync(s.Tenant, (await members.FindMemberAsync(s.Tenant, onMembership, Ct))!.Id, "alex", Ct);

        (await members.MemberHoldsUsernameAsync(s.Tenant, "sam", Ct, onSubject)).Should().BeFalse("its own subject row");
        (await members.MemberHoldsUsernameAsync(s.Tenant, "sam", Ct, onMembership)).Should().BeTrue("another member's subject row");
        (await members.MemberHoldsUsernameAsync(s.Tenant, "sam", Ct)).Should().BeTrue();
        (await members.MemberHoldsUsernameAsync(s.Tenant, "alex", Ct, onMembership)).Should().BeFalse("its own membership row");
        (await members.MemberHoldsUsernameAsync(s.Tenant, "alex", Ct, onSubject)).Should().BeTrue("another member's membership row");
        (await members.MemberHoldsUsernameAsync(s.Tenant, "alex", Ct)).Should().BeTrue();
    }

    [Fact]
    public async Task EnrolmentsChoosingDifferentUsernames_BothJoin()
    {
        var s = await SeedAsync("different");

        (await Service(s).AcceptEnrolmentAsync(s.Token, s.First, s.Tenant, "sam")).Success.Should().BeTrue();
        (await Service(s).AcceptEnrolmentAsync(s.Token, s.Second, s.Tenant, "alex")).Success.Should().BeTrue();

        (await MembershipUsernameAsync(s, s.Second)).Should().Be("alex");
    }
}
