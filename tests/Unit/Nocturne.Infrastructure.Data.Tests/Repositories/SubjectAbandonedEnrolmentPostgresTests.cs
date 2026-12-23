using Nocturne.Core.Models.Authorization;
using Nocturne.Tests.Shared.Infrastructure;
using Npgsql;

namespace Nocturne.Infrastructure.Data.Tests.Repositories;

/// <summary>
/// <see cref="SubjectRepository.DeleteAbandonedEnrolmentAsync"/> on PostgreSQL under the runtime role,
/// from a context pinned to no tenant as the creation link's host is: the subject row lock, the
/// cascades through the passkey, session and recovery code tables, and a membership of any tenant,
/// which an unpinned context reads.
/// </summary>
[Trait("Category", "Integration")]
public class SubjectAbandonedEnrolmentPostgresTests(SubjectAbandonedEnrolmentPostgresTests.Database database)
    : IClassFixture<SubjectAbandonedEnrolmentPostgresTests.Database>
{
    private static readonly CancellationToken Ct = CancellationToken.None;

    public sealed class Database() : MigratedDatabase("abandoned_enrolment");

    private NocturneDbContext Context(Guid tenant) =>
        TestContexts.Context(database.AppConnectionString, tenant, npgsql: TestContexts.RetryingBriefly);

    private SubjectRepository Subjects(TestAuditActor? actor = null) =>
        new(new SuppliedContextFactory(() => actor is null ? Context(Guid.Empty) : Context(Guid.Empty).ActingAs(actor)),
            AccountLinkRoutes.Off, time: TimeProvider.System);

    /// <summary>An enrolment subject holding the passkey its ceremony stored, a live session and recovery codes.</summary>
    private async Task<(Guid Subject, Guid Passkey)> EnrolmentAsync(string username)
    {
        var subject = await Subjects().CreateAsync(new NewSubject(username, Username: username), Ct);
        var passkey = Guid.CreateVersion7();
        await using var db = Context(Guid.Empty);
        db.PasskeyCredentials.Add(new PasskeyCredentialEntity
        {
            Id = passkey,
            SubjectId = subject,
            CredentialId = passkey.ToByteArray(),
            PublicKey = [1],
            CreatedAt = DateTime.UtcNow,
        });
        db.RefreshTokens.Add(new RefreshTokenEntity
        {
            Id = Guid.CreateVersion7(),
            TokenHash = Guid.NewGuid().ToString("N"),
            SubjectId = subject,
            IssuedAt = DateTime.UtcNow,
            ExpiresAt = DateTime.UtcNow.AddDays(7),
        });
        db.RecoveryCodes.Add(new RecoveryCodeEntity { Id = Guid.CreateVersion7(), SubjectId = subject, CodeHash = "hash" });
        await db.SaveChangesAsync(Ct);
        return (subject, passkey);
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
    public async Task An_abandoned_enrolment_goes_with_its_passkey_session_and_codes()
    {
        var username = $"inv-{Guid.NewGuid():N}";
        var (subject, passkey) = await EnrolmentAsync(username);

        (await Subjects().DeleteAbandonedEnrolmentAsync(subject, new EnrolmentMatch.Invite(username), passkey, "rollback", Ct))
            .Should().BeTrue();

        await using var db = TestContexts.Context(database.MigratorConnectionString, Guid.Empty);
        (await db.Subjects.AnyAsync(s => s.Id == subject, Ct)).Should().BeFalse();
        (await db.PasskeyCredentials.AnyAsync(c => c.SubjectId == subject, Ct)).Should().BeFalse();
        (await db.RefreshTokens.AnyAsync(t => t.SubjectId == subject, Ct)).Should().BeFalse();
        (await db.RecoveryCodes.AnyAsync(c => c.SubjectId == subject, Ct)).Should().BeFalse();
        var row = await db.AuthAuditLog.SingleAsync(a => a.TargetSubjectId == subject, Ct);
        row.EventType.Should().Be("subject_deleted");
        JsonDocument.Parse(row.DetailsJson!).RootElement.GetProperty("reason").GetString().Should().Be("rollback");
    }

    /// <summary>An undone enrolment is a request with no caller: the row names the subject, not an anonymous actor.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_enrolment_undone_with_no_caller_names_the_subject_as_actor_unless_the_system_undid_it(bool bySystem)
    {
        var username = $"inv-{Guid.NewGuid():N}";
        var (subject, passkey) = await EnrolmentAsync(username);

        (await Subjects(new TestAuditActor { IsSystem = bySystem }).DeleteAbandonedEnrolmentAsync(
                subject, new EnrolmentMatch.Invite(username), passkey, "rollback", Ct))
            .Should().BeTrue();

        await using var db = TestContexts.Context(database.MigratorConnectionString, Guid.Empty);
        var row = await db.AuthAuditLog.SingleAsync(a => a.TargetSubjectId == subject, Ct);
        row.ActorSubjectId.Should().Be(bySystem ? null : subject);
        row.ActorCredential.Should().Be(bySystem ? "system" : null);
    }

    [Fact]
    public async Task An_enrolment_whose_deletion_row_is_refused_is_kept_with_its_passkey()
    {
        var username = $"inv-{Guid.NewGuid():N}";
        var (subject, passkey) = await EnrolmentAsync(username);

        await using (await RowRefusal.OfSubjectDeletedAsync(database.MigratorConnectionString, subject))
        {
            var delete = () => Subjects().DeleteAbandonedEnrolmentAsync(
                subject, new EnrolmentMatch.Invite(username), passkey, "rollback", Ct);

            await delete.Should().ThrowAsync<DbUpdateException>();
        }

        await using var db = TestContexts.Context(database.MigratorConnectionString, Guid.Empty);
        (await db.Subjects.AnyAsync(s => s.Id == subject, Ct)).Should().BeTrue();
        (await db.PasskeyCredentials.AnyAsync(c => c.Id == passkey, Ct)).Should().BeTrue();
    }

    [Fact]
    public async Task An_enrolment_that_holds_a_membership_of_any_tenant_is_kept_with_its_passkey()
    {
        var username = $"inv-{Guid.NewGuid():N}";
        var (subject, passkey) = await EnrolmentAsync(username);
        var tenant = await TenantAsync();
        await using (var db = Context(tenant))
        {
            db.TenantMembers.Add(new TenantMemberEntity { Id = Guid.CreateVersion7(), TenantId = tenant, SubjectId = subject });
            await db.SaveChangesAsync(Ct);
        }

        (await Subjects().DeleteAbandonedEnrolmentAsync(subject, new EnrolmentMatch.Invite(username), passkey, "rollback", Ct))
            .Should().BeFalse();

        await using var after = TestContexts.Context(database.MigratorConnectionString, Guid.Empty);
        (await after.Subjects.AnyAsync(s => s.Id == subject, Ct)).Should().BeTrue();
        (await after.PasskeyCredentials.AnyAsync(c => c.Id == passkey, Ct)).Should().BeTrue();
    }

    [Fact]
    public async Task A_membership_written_while_the_delete_waits_on_the_subject_row_keeps_the_enrolment()
    {
        var username = $"inv-{Guid.NewGuid():N}";
        var (subject, passkey) = await EnrolmentAsync(username);
        var tenant = await TenantAsync();

        await using var member = new NpgsqlConnection(database.AppConnectionString);
        await member.OpenAsync();
        await using var join = await member.BeginTransactionAsync();
        await member.PinTenantAsync(tenant, local: true);
        await using (var cmd = member.CreateCommand())
        {
            cmd.Transaction = join;
            cmd.CommandText = "INSERT INTO tenant_members (id, tenant_id, subject_id) VALUES (@id, @tenant, @subject)";
            cmd.Parameters.Add(new NpgsqlParameter("@id", Guid.CreateVersion7()));
            cmd.Parameters.Add(new NpgsqlParameter("@tenant", tenant));
            cmd.Parameters.Add(new NpgsqlParameter("@subject", subject));
            await cmd.ExecuteNonQueryAsync();
        }

        var delete = Task.Run(() =>
            Subjects().DeleteAbandonedEnrolmentAsync(subject, new EnrolmentMatch.Invite(username), passkey, "rollback", Ct));
        await PostgresLockWaits.UntilBlockedByAsync(database.MigratorConnectionString, member.ProcessID, delete);
        await join.CommitAsync();

        (await delete).Should().BeFalse();
        await using var after = TestContexts.Context(database.MigratorConnectionString, Guid.Empty);
        (await after.Subjects.AnyAsync(s => s.Id == subject, Ct)).Should().BeTrue();
        (await after.TenantMembers.IgnoreQueryFilters().AnyAsync(m => m.SubjectId == subject, Ct)).Should().BeTrue();
    }
}
