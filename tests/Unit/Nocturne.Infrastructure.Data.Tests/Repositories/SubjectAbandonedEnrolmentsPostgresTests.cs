using Microsoft.EntityFrameworkCore.Diagnostics;
using Nocturne.Core.Contracts.Auth;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.Identity;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Tests.Shared.Infrastructure;
using Npgsql;

namespace Nocturne.Infrastructure.Data.Tests.Repositories;

/// <summary>
/// <see cref="SubjectRepository.DeleteAbandonedEnrolmentsAsync"/> on PostgreSQL under the runtime role: it takes the
/// subjects an options step left, of either kind, and none that is young, holds anything, or came from elsewhere.
/// </summary>
[Trait("Category", "Integration")]
public class SubjectAbandonedEnrolmentsPostgresTests(SubjectAbandonedEnrolmentsPostgresTests.Database database)
    : IClassFixture<SubjectAbandonedEnrolmentsPostgresTests.Database>
{
    private static readonly CancellationToken Ct = CancellationToken.None;
    private static readonly DateTime Cutoff = DateTime.UtcNow.AddDays(-1);

    public sealed class Database() : MigratedDatabase("abandoned_enrolments");

    private NocturneDbContext Context(Guid tenant, params IInterceptor[] interceptors) =>
        TestContexts.Context(
            database.AppConnectionString, tenant, interceptors, o => o.ExecutionStrategy(d => new RetryOnTransientFault(d)));

    private SubjectRepository Subjects(params IInterceptor[] interceptors) =>
        new(new SuppliedContextFactory(() => Context(Guid.Empty, interceptors).ActingAs(new TestAuditActor { IsSystem = true })),
            AccountLinkRoutes.Off, time: TimeProvider.System);

    private Task<int> CleanAsync(int batchSize = 100) => Subjects().DeleteAbandonedEnrolmentsAsync(Cutoff, batchSize, Ct);

    private static NewSubject Invited(Guid id) => new("Invited", Username: $"u-{id:N}", Id: id);

    private static NewSubject Requested(Guid id) => new(
        "Requested", Username: $"u-{id:N}", Id: id, IsActive: false, ApprovalStatus: nameof(ApprovalStatus.Pending), AccessRequestMessage: "please");

    /// <summary>A subject written as <paramref name="subject"/> has it, two days before now unless <paramref name="age"/> says otherwise.</summary>
    private async Task<Guid> LeftAsync(Func<Guid, NewSubject> subject, TimeSpan? age = null)
    {
        var id = await Subjects().CreateAsync(subject(Guid.CreateVersion7()), Ct);
        await using var db = Context(Guid.Empty);
        await db.Subjects.Where(s => s.Id == id).ExecuteUpdateAsync(
            s => s.SetProperty(x => x.CreatedAt, DateTime.UtcNow - (age ?? TimeSpan.FromDays(2))), Ct);
        return id;
    }

    private async Task<bool> ExistsAsync(Guid subject)
    {
        await using var db = Context(Guid.Empty);
        return await db.Subjects.AnyAsync(s => s.Id == subject, Ct);
    }

    private async Task<Guid> TenantAsync()
    {
        var tenant = Guid.NewGuid();
        await using var db = TestContexts.Context(database.MigratorConnectionString, Guid.Empty);
        db.Tenants.Add(new TenantEntity { Id = tenant, Slug = $"t-{tenant:N}", DisplayName = "Tenant", IsActive = true });
        await db.SaveChangesAsync(Ct);
        return tenant;
    }

    [Fact]
    public async Task It_removes_what_an_invite_and_an_access_request_left_and_records_each()
    {
        await TenantAsync();
        var invited = await LeftAsync(Invited);
        var requested = await LeftAsync(Requested);

        (await CleanAsync()).Should().BeGreaterThanOrEqualTo(2);

        (await ExistsAsync(invited)).Should().BeFalse();
        (await ExistsAsync(requested)).Should().BeFalse();
        await using var db = Context(Guid.Empty);
        var rows = await db.AuthAuditLog.AsNoTracking()
            .Where(a => a.TargetSubjectId == invited || a.TargetSubjectId == requested).ToListAsync(Ct);
        rows.Should().HaveCount(2).And.OnlyContain(r =>
            r.EventType == AuthAuditEventType.SubjectDeleted && r.ActorCredential == "system"
            && r.DetailsJson!.Contains("abandoned_enrolment"));
    }

    [Fact]
    public async Task It_removes_one_whose_passkey_was_stored_and_taken_back()
    {
        var requested = await LeftAsync(Requested);
        var passkeys = new PasskeyCredentialRepository(new SuppliedContextFactory(() => Context(Guid.Empty)));
        var passkey = await passkeys.CreateAsync(Passkey(requested), Ct);
        (await passkeys.RemoveAsync(passkey, requested, Ct)).Should().BeTrue();

        await CleanAsync();

        (await ExistsAsync(requested)).Should().BeFalse();
    }

    [Fact]
    public async Task It_walks_every_batch_and_past_the_ones_it_keeps()
    {
        var tenant = await TenantAsync();
        var kept = await LeftAsync(Invited);
        await RequestAsync(tenant, kept);
        var left = new List<Guid>();
        for (var i = 0; i < 5; i++)
            left.Add(await LeftAsync(Invited));

        (await CleanAsync(batchSize: 2)).Should().BeGreaterThanOrEqualTo(5);

        foreach (var subject in left)
            (await ExistsAsync(subject)).Should().BeFalse();
        (await ExistsAsync(kept)).Should().BeTrue();
    }

    [Fact]
    public async Task It_keeps_one_that_may_still_be_finished()
    {
        var young = await LeftAsync(Invited, TimeSpan.FromHours(23));

        await CleanAsync();

        (await ExistsAsync(young)).Should().BeTrue();
    }

    private static NewPasskeyCredential Passkey(Guid subject) =>
        new(subject, Guid.NewGuid().ToByteArray(), [1], 0, [], null, null, DateTime.UtcNow);

    [Fact]
    public async Task A_passkey_stored_after_the_account_went_is_refused_as_a_missing_reference()
    {
        var subject = await LeftAsync(Invited);
        await CleanAsync();

        var storing = () => new PasskeyCredentialRepository(new SuppliedContextFactory(() => Context(Guid.Empty)))
            .CreateAsync(Passkey(subject), Ct);

        (await storing.Should().ThrowAsync<DbUpdateException>()).Which.IsForeignKeyViolation().Should().BeTrue();
    }

    private async Task RequestAsync(Guid tenant, Guid subject) =>
        await new TenantMembershipRepository(new SuppliedContextFactory(() => Context(tenant)), AccountLinkRoutes.Off)
            .CreateRequestAsync(new NewMembershipRequest(tenant, subject, null, DateTime.UtcNow), Ct);

    private async Task AddAsync(Guid tenant, object row)
    {
        await using var db = Context(tenant);
        db.Add(row);
        await db.SaveChangesAsync(Ct);
    }

    private async Task SetAsync(string assignment, Guid subject)
    {
        await using var conn = new NpgsqlConnection(database.MigratorConnectionString);
        await conn.OpenAsync(Ct);
        await conn.ExecuteAsync($"UPDATE subjects SET {assignment} WHERE id = @id;", ("id", subject));
    }

    public enum Holds
    {
        Passkey, Membership, PendingRequest, RecoveryCode, Session, EndedMembership, GlobalRole, SetupOwnerRecord, LoginCode,
    }

    public static TheoryData<Holds, bool> EachHoldOfEachKind()
    {
        var cases = new TheoryData<Holds, bool>();
        foreach (var holds in Enum.GetValues<Holds>())
        {
            cases.Add(holds, false);
            cases.Add(holds, true);
        }

        return cases;
    }

    [Theory]
    [MemberData(nameof(EachHoldOfEachKind))]
    public async Task It_keeps_one_that_holds_anything_or_is_named_anywhere(Holds holds, bool accessRequest)
    {
        var tenant = await TenantAsync();
        await TenantAsync();
        var subject = await LeftAsync(accessRequest ? Requested : Invited);
        switch (holds)
        {
            case Holds.Passkey:
                await new PasskeyCredentialRepository(new SuppliedContextFactory(() => Context(tenant))).CreateAsync(Passkey(subject), Ct);
                break;
            case Holds.Membership:
                await AddAsync(tenant, new TenantMemberEntity { Id = Guid.CreateVersion7(), TenantId = tenant, SubjectId = subject });
                break;
            case Holds.PendingRequest:
                await RequestAsync(tenant, subject);
                break;
            case Holds.RecoveryCode:
                await AddAsync(tenant, new RecoveryCodeEntity { Id = Guid.CreateVersion7(), SubjectId = subject, CodeHash = "hash" });
                break;
            case Holds.Session:
                await AddAsync(tenant, new RefreshTokenEntity
                {
                    Id = Guid.CreateVersion7(),
                    TokenHash = Guid.NewGuid().ToString("N"),
                    SubjectId = subject,
                    IssuedAt = DateTime.UtcNow,
                    ExpiresAt = DateTime.UtcNow.AddDays(7),
                });
                break;
            case Holds.EndedMembership:
                var members = new TenantMembershipRepository(new SuppliedContextFactory(() => Context(tenant)), AccountLinkRoutes.Off);
                (await members.AddMemberAsync(new NewTenantMember(tenant, subject, []) { How = MembershipJoinHow.Direct, By = null }, Ct))
                    .Should().BeTrue();
                await RemoveMembershipRowAsync(subject);
                break;
            case Holds.GlobalRole:
                var role = new RoleEntity { Id = Guid.CreateVersion7(), Name = $"r-{subject:N}" };
                await AddAsync(tenant, role);
                await AddAsync(tenant, new SubjectRoleEntity { SubjectId = subject, RoleId = role.Id });
                break;
            case Holds.SetupOwnerRecord:
                await using (var conn = new NpgsqlConnection(database.MigratorConnectionString))
                {
                    await conn.OpenAsync(Ct);
                    await conn.ExecuteAsync("UPDATE tenants SET setup_owner_subject_id = @id WHERE id = @tenant;", ("id", subject), ("tenant", tenant));
                }
                break;
            case Holds.LoginCode:
                await AddAsync(tenant, new LoginCodeEntity
                {
                    Id = Guid.CreateVersion7(),
                    TenantId = tenant,
                    SubjectId = subject,
                    CodeHash = Guid.NewGuid().ToString("N"),
                    Purpose = LoginCodePurpose.Recovery,
                    ExpiresAt = DateTime.UtcNow.AddHours(1),
                });
                break;
        }

        await CleanAsync();

        (await ExistsAsync(subject)).Should().BeTrue();
    }

    /// <summary>Ends the subject's membership as its row alone going would, leaving only its audit rows.</summary>
    private async Task RemoveMembershipRowAsync(Guid subject)
    {
        await using var conn = new NpgsqlConnection(database.MigratorConnectionString);
        await conn.OpenAsync(Ct);
        await conn.ExecuteAsync("DELETE FROM tenant_members WHERE subject_id = @id;", ("id", subject));
    }

    [Theory]
    [InlineData("username = NULL")]
    [InlineData("email = 'a@example.test'")]
    [InlineData("notes = 'a device'")]
    [InlineData("original_id = '5f1e1e1e1e1e1e1e1e1e1e1e'")]
    [InlineData("preferences = '{}'::jsonb")]
    [InlineData("preferred_language = 'en'")]
    [InlineData("avatar_url = '/a'")]
    [InlineData("last_login_at = now()")]
    [InlineData("is_active = false")]
    [InlineData("approval_status = 'Denied'")]
    [InlineData("access_request_message = 'please'")]
    [InlineData("is_system_subject = true")]
    [InlineData("is_demo_subject = true")]
    [InlineData("is_platform_admin = true")]
    public async Task It_keeps_one_the_options_step_did_not_write(string assignment)
    {
        var subject = await LeftAsync(Invited);
        await SetAsync(assignment, subject);

        await CleanAsync();

        (await ExistsAsync(subject)).Should().BeTrue();
    }

    [Fact]
    public async Task It_keeps_one_that_joins_while_the_delete_waits_for_its_row()
    {
        var tenant = await TenantAsync();
        var subject = await LeftAsync(Invited);
        await using var member = new NpgsqlConnection(database.AppConnectionString);
        await member.OpenAsync(Ct);
        await using var join = await member.BeginTransactionAsync(Ct);
        await member.PinTenantAsync(tenant, local: true);
        await member.ExecuteAsync(
            "INSERT INTO tenant_members (id, tenant_id, subject_id) VALUES (@id, @tenant, @subject);",
            ("id", Guid.CreateVersion7()), ("tenant", tenant), ("subject", subject));

        var cleaning = Task.Run(() => CleanAsync());
        await PostgresLockWaits.UntilBlockedByAsync(database.MigratorConnectionString, member.ProcessID, cleaning);
        await join.CommitAsync(Ct);
        await cleaning;

        (await ExistsAsync(subject)).Should().BeTrue();
    }

    [Theory]
    [InlineData(TransactionFault.BeforeCommit)]
    [InlineData(TransactionFault.AfterCommit)]
    public async Task A_batch_whose_commit_reports_failure_is_removed_and_recorded_once(TransactionFault at)
    {
        await CleanAsync();
        var subject = await LeftAsync(Invited);
        var fault = new FirstTransactionFault(at);

        (await Subjects(fault).DeleteAbandonedEnrolmentsAsync(Cutoff, 100, Ct)).Should().Be(1);

        fault.Fired.Should().BeTrue();
        (await ExistsAsync(subject)).Should().BeFalse();
        await using var db = Context(Guid.Empty);
        (await db.AuthAuditLog.CountAsync(a => a.TargetSubjectId == subject, Ct)).Should().Be(1);
    }
}
