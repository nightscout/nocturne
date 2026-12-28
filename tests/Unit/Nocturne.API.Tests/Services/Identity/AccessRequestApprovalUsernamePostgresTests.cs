using System.Data.Common;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.API.Services.Auth;
using Nocturne.API.Services.Identity;
using Nocturne.API.Tests.Infrastructure;
using Nocturne.Core.Contracts.Identity;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.Notifications;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.Identity;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.API.Tests.Services.Identity;

/// <summary>
/// Approving an access request stores its username on the membership it makes, on PostgreSQL under
/// the runtime role, and a member who takes that username between the check and the save sends the
/// approval to the next free variant rather than failing it.
/// </summary>
[Trait("Category", "Integration")]
public class AccessRequestApprovalUsernamePostgresTests(AccessRequestApprovalUsernamePostgresTests.Database database)
    : IClassFixture<AccessRequestApprovalUsernamePostgresTests.Database>
{
    private static readonly CancellationToken Ct = CancellationToken.None;

    public sealed class Database() : MigratedDatabase("access_request_approval_username");

    /// <summary>Runs <paramref name="first"/> once, as the first save of any context it is on begins.</summary>
    private sealed class BeforeTheFirstSave(Func<Task> first) : SaveChangesInterceptor
    {
        private bool _fired;

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (!_fired)
            {
                _fired = true;
                await first();
            }
            return result;
        }
    }

    /// <summary>Runs <paramref name="first"/> once, before the first transaction of any context it is on begins.</summary>
    private sealed class BeforeTheTransaction(Func<Task> first) : DbTransactionInterceptor
    {
        private bool _fired;

        public override async ValueTask<InterceptionResult<DbTransaction>> TransactionStartingAsync(
            DbConnection connection, TransactionStartingEventData eventData, InterceptionResult<DbTransaction> result,
            CancellationToken cancellationToken = default)
        {
            if (!_fired)
            {
                _fired = true;
                await first();
            }
            return result;
        }
    }

    private sealed record Seeded(Guid Tenant, Guid Caretaker, Guid Requestor);

    private SuppliedContextFactory Contexts(Guid tenant, params IInterceptor[] interceptors) =>
        new(() => TestContexts.Context(database.AppConnectionString, tenant, interceptors));

    private TenantMembershipRepository Members(Guid tenant) => new(Contexts(tenant), AccountLinkRoutes.Off);

    private SubjectRepository Subjects(Guid tenant) => new(Contexts(tenant), AccountLinkRoutes.Off, time: TimeProvider.System);

    private async Task<Seeded> SeedAsync(string slug)
    {
        var tenant = Guid.NewGuid();
        await NpgsqlTestCommands.SeedTenantAsync(
            database.MigratorConnectionString, tenant, $"{slug}-{tenant:N}", "access-request-username-test");
        await Members(tenant).SeedRolesAsync(tenant, Ct);
        var caretaker = (await Members(tenant).FindRoleIdBySlugAsync(tenant, RoleSeeds.Caretaker, Ct))!.Value;
        var requestor = await Subjects(tenant).CreateAsync(
            new NewSubject("Sam", Username: "sam", IsActive: false, ApprovalStatus: nameof(ApprovalStatus.Pending),
                AccessRequestTenantId: tenant), Ct);
        return new Seeded(tenant, caretaker, requestor);
    }

    private async Task<Guid> AddMemberAsync(Seeded s, string username)
    {
        var holder = await Subjects(s.Tenant).CreateAsync(new NewSubject($"holder-{Guid.NewGuid():N}"), Ct);
        (await Members(s.Tenant).AddMemberAsync(
            new NewTenantMember(s.Tenant, holder, [s.Caretaker], Username: username) { How = MembershipJoinHow.Direct, By = null },
            Ct)).Should().BeTrue();
        return holder;
    }

    private static ITenantRoleService Roles() => Mock.Of<ITenantRoleService>(r => r.ValidateRoleGrantAsync(
            It.IsAny<Guid>(), It.IsAny<IReadOnlyCollection<Guid>>(), It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>())
        == Task.FromResult(RoleGrantValidation.Valid));

    /// <summary>
    /// Approves the request on the platform administrator's page (<see cref="AccessRequestService"/>)
    /// or as the tenant's owners decide the membership request it filed (<see cref="MembershipRequestService"/>).
    /// </summary>
    private async Task<bool> ApproveAsync(Seeded s, string path, params IInterceptor[] interceptors)
    {
        if (path == "admin")
        {
            var result = await new AccessRequestService(
                    Subjects(s.Tenant), Members(s.Tenant), new TenantRepository(Contexts(s.Tenant)), Roles(), TimeProvider.System,
                    NullLogger<AccessRequestService>.Instance, TestDirectMembership.Build(Contexts(s.Tenant, interceptors), TimeProvider.System))
                .ApproveAsync(s.Requestor, s.Tenant, [s.Caretaker], null, false, null, ["*"], null, caller: null, Ct);
            return result.Outcome == ApproveAccessRequestOutcome.Approved;
        }

        var requestId = await Members(s.Tenant).CreateRequestAsync(
            new NewMembershipRequest(s.Tenant, s.Requestor, null, DateTime.UtcNow), Ct);
        var decided = await new MembershipRequestService(
                new TenantRepository(Contexts(s.Tenant)), Members(s.Tenant), Subjects(s.Tenant), Contexts(s.Tenant, interceptors),
                Roles(), Mock.Of<IInAppNotificationService>(), Mock.Of<IAuthAuditService>(), TimeProvider.System,
                NullLogger<MembershipRequestService>.Instance, AccountLinkRoutes.Off, TestDirectMembership.Build(Contexts(s.Tenant, interceptors), TimeProvider.System))
            .ApproveRequestAsync(requestId, s.Tenant, [s.Caretaker], Guid.NewGuid(), ["*"], accessEndsAt: null, caller: null, ct: Ct);
        return decided.Success;
    }

    private async Task<(string? Membership, string? Subject)> UsernamesAsync(Seeded s, Guid subject) =>
        ((await Members(s.Tenant).FindMemberAsync(s.Tenant, subject, Ct))?.Username,
            (await Subjects(s.Tenant).GetAsync(subject, Ct))?.Username);

    [Theory]
    [InlineData("admin")]
    [InlineData("owner")]
    public async Task An_approval_stores_the_requests_username_on_the_membership_and_the_subject(string path)
    {
        var s = await SeedAsync("stores");

        (await ApproveAsync(s, path)).Should().BeTrue();

        (await UsernamesAsync(s, s.Requestor)).Should().Be(("sam", "sam"));
    }

    [Theory]
    [InlineData("admin")]
    [InlineData("owner")]
    public async Task An_approval_that_a_member_beat_to_the_username_takes_the_next_free_variant_and_succeeds(string path)
    {
        var s = await SeedAsync("raced");
        Guid holder = default;

        var approved = await ApproveAsync(s, path, new BeforeTheFirstSave(async () => holder = await AddMemberAsync(s, "sam")));

        approved.Should().BeTrue();
        (await UsernamesAsync(s, s.Requestor)).Should().Be(("sam-2", "sam-2"));
        (await UsernamesAsync(s, holder)).Membership.Should().Be("sam");
    }

    [Fact]
    public async Task An_approval_that_a_denial_beat_admits_nobody()
    {
        var s = await SeedAsync("denied");
        var request = await Members(s.Tenant).CreateRequestAsync(new NewMembershipRequest(s.Tenant, s.Requestor, null, DateTime.UtcNow), Ct);
        var denies = new MembershipRequestService(
            new TenantRepository(Contexts(s.Tenant)), Members(s.Tenant), Subjects(s.Tenant), Contexts(s.Tenant),
            Roles(), Mock.Of<IInAppNotificationService>(), Mock.Of<IAuthAuditService>(), TimeProvider.System,
            NullLogger<MembershipRequestService>.Instance, AccountLinkRoutes.Off, TestDirectMembership.Build(Contexts(s.Tenant), TimeProvider.System));

        var approved = await ApproveAsync(s, "admin", new BeforeTheTransaction(async () =>
            (await denies.DenyRequestAsync(request, s.Tenant, Guid.NewGuid(), Ct)).Success.Should().BeTrue()));

        approved.Should().BeFalse();
        (await Members(s.Tenant).FindMemberAsync(s.Tenant, s.Requestor, Ct)).Should().BeNull();
        (await Subjects(s.Tenant).GetAsync(s.Requestor, Ct))!.ApprovalStatus.Should().Be(nameof(ApprovalStatus.Denied));
    }

    [Fact]
    public async Task An_owner_approving_a_member_of_another_tenant_writes_no_username_on_the_membership()
    {
        var s = await SeedAsync("active");
        await Subjects(s.Tenant).UpdateAsync(s.Requestor, SubjectEdit.AccessApproved, Ct);

        (await ApproveAsync(s, "owner")).Should().BeTrue();

        (await UsernamesAsync(s, s.Requestor)).Should().Be(((string?)null, "sam"));
    }
}
