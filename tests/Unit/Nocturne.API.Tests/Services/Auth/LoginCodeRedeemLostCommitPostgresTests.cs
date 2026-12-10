using Nocturne.API.Services.Auth;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Tests.Shared.Infrastructure;
using Npgsql;

namespace Nocturne.API.Tests.Services.Auth;

/// <summary>
/// A login code redeem whose commit landed but reported failure redeems the code, though a later issue
/// pruned the consumed code before the commit was checked, and the work behind it is not run again.
/// On PostgreSQL, where the commit is judged by its transaction.
/// </summary>
[Trait("Category", "Integration")]
public class LoginCodeRedeemLostCommitPostgresTests(LoginCodeRedeemLostCommitPostgresTests.Database database)
    : IClassFixture<LoginCodeRedeemLostCommitPostgresTests.Database>
{
    private static readonly LoginCodePurpose Purpose = LoginCodePurpose.Login;
    private static readonly AuthAuditActor Actor = new(null, "test");

    public sealed class Database() : MigratedDatabase("login_code_redeem_lost_commit");

    private static LoginCodeService Codes()
    {
        var jwt = new Mock<IJwtService>();
        jwt.Setup(j => j.GenerateRefreshToken()).Returns(() => Guid.NewGuid().ToString("N"));
        return new LoginCodeService(jwt.Object, new Mock<IAuthAuditService>().Object, TimeProvider.System);
    }

    private NocturneDbContext Context(Guid tenant) => TestContexts.Context(database.AppConnectionString, tenant);

    [Fact]
    public async Task A_redeem_whose_commit_reports_failure_but_landed_redeems_though_a_later_issue_pruned_the_code()
    {
        var (tenant, subject) = await SeedSubjectAsync();
        var codes = Codes();
        await using var issuing = Context(tenant);
        var code = await codes.IssueAsync(issuing, subject, Purpose, null, null, Actor);
        var fault = new FirstTransactionFault(TransactionFault.AfterCommit, async () =>
        {
            await using var later = Context(tenant);
            await codes.IssueAsync(later, subject, Purpose, null, null, Actor);
        });
        var spent = 0;
        await using var redeeming = TestContexts.Context(
            database.AppConnectionString, tenant, [fault], o => o.ExecutionStrategy(d => new RetryOnTransientFault(d)));

        var redeemed = await codes.RedeemAsync(
            redeeming, code.Code, [Purpose], admits: null,
            withSpend: (_, _) =>
            {
                spent++;
                return Task.CompletedTask;
            },
            null, null);

        fault.Fired.Should().BeTrue();
        redeemed.Should().NotBeNull();
        redeemed!.SubjectId.Should().Be(subject);
        spent.Should().Be(1);
    }

    [Fact]
    public async Task A_redeem_whose_commit_was_rolled_back_redeems_the_code_by_its_replay()
    {
        var (tenant, subject) = await SeedSubjectAsync();
        var codes = Codes();
        await using var issuing = Context(tenant);
        var code = await codes.IssueAsync(issuing, subject, Purpose, null, null, Actor);
        var fault = new FirstTransactionFault(TransactionFault.BeforeCommit);
        await using var redeeming = TestContexts.Context(
            database.AppConnectionString, tenant, [fault], o => o.ExecutionStrategy(d => new RetryOnTransientFault(d)));

        var redeemed = await codes.RedeemAsync(redeeming, code.Code, [Purpose], admits: null, withSpend: null, null, null);

        fault.Fired.Should().BeTrue();
        redeemed.Should().NotBeNull();
        await using var again = Context(tenant);
        (await codes.RedeemAsync(again, code.Code, [Purpose], admits: null, withSpend: null, null, null))
            .Should().BeNull("the replay consumed the code");
    }

    private async Task<(Guid Tenant, Guid Subject)> SeedSubjectAsync()
    {
        var tenant = Guid.NewGuid();
        var subject = Guid.CreateVersion7();
        await using (var conn = new NpgsqlConnection(database.MigratorConnectionString))
        {
            await conn.OpenAsync();
            await conn.SeedTenantAsync(tenant, $"redeem-{tenant:N}", "login-code-redeem-test");
        }
        await using var seed = Context(tenant);
        seed.Subjects.Add(new SubjectEntity { Id = subject, Name = "Rhys", IsActive = true });
        seed.TenantMembers.Add(new TenantMemberEntity { Id = Guid.CreateVersion7(), TenantId = tenant, SubjectId = subject });
        await seed.SaveChangesAsync();
        return (tenant, subject);
    }
}
