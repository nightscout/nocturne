using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Nocturne.API.Controllers.Authentication;
using Nocturne.API.Services.Auth;
using Nocturne.API.Services.Identity;
using Nocturne.API.Tests.TestDoubles;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models.Configuration;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Tests.Shared.Infrastructure;
using Npgsql;

namespace Nocturne.API.Tests.Services.Auth;

/// <summary>
/// A recovery code and what it buys land together, on PostgreSQL under the runtime role: a code whose
/// session cannot be handed over stays live, and the member's own codes are cancelled only by a claim
/// that commits.
/// </summary>
[Trait("Category", "Integration")]
public class RecoveryCodeSpendPostgresTests(RecoveryCodeSpendPostgresTests.Database database)
    : IClassFixture<RecoveryCodeSpendPostgresTests.Database>
{
    private static readonly CancellationToken Ct = CancellationToken.None;

    public sealed class Database() : MigratedDatabase("recovery_code_spend");

    private sealed record Member(Guid Tenant, Guid Subject, string Username, List<string> Codes);

    private SuppliedContextFactory Contexts(Guid tenant, params IInterceptor[] interceptors) => new(() =>
        TestContexts.Context(
            database.AppConnectionString, tenant, interceptors, o => o.ExecutionStrategy(d => new RetryOnTransientFault(d))));

    /// <summary>As <see cref="Contexts"/>, but a transient failure is not retried, so it fails the request.</summary>
    private SuppliedContextFactory Failing(Guid tenant, params IInterceptor[] interceptors) =>
        new(() => TestContexts.Context(database.AppConnectionString, tenant, interceptors));

    private static RecoveryCodeService Codes(INocturneDbContextFactory contexts) =>
        new(new RecoveryCodeRepository(contexts), new PasskeyCredentialRepository(contexts));

    private static LoginCodeService LoginCodes()
    {
        var jwt = new Mock<IJwtService>();
        jwt.Setup(j => j.GenerateRefreshToken()).Returns(() => Guid.NewGuid().ToString("N"));
        return new LoginCodeService(jwt.Object, Mock.Of<IAuthAuditService>(), TimeProvider.System);
    }

    private async Task<Member> SeedMemberAsync()
    {
        var tenant = Guid.NewGuid();
        var subject = Guid.CreateVersion7();
        var username = $"m-{subject:N}";
        await using (var conn = new NpgsqlConnection(database.MigratorConnectionString))
        {
            await conn.OpenAsync();
            await conn.SeedTenantAsync(tenant, $"spend-{tenant:N}", "recovery-code-spend-test");
        }

        await using (var seed = await Contexts(tenant).CreateAsync(Ct))
        {
            seed.Subjects.Add(new SubjectEntity { Id = subject, Name = "Member", Username = username, IsActive = true });
            seed.TenantMembers.Add(new TenantMemberEntity
            {
                Id = Guid.CreateVersion7(),
                TenantId = tenant,
                SubjectId = subject,
                Username = username,
            });
            await seed.SaveChangesAsync(Ct);
        }

        return new Member(tenant, subject, username, await Codes(Contexts(tenant)).GenerateCodesAsync(subject));
    }

    /// <summary>
    /// The controller with an issued code claimed on <paramref name="claim"/>, the session stored on
    /// <paramref name="session"/> and the trusted devices of <paramref name="devices"/>.
    /// </summary>
    private PasskeyController Controller(
        Member member,
        INocturneDbContextFactory? claim = null,
        INocturneDbContextFactory? session = null,
        ITrustedDeviceService? devices = null)
    {
        var contexts = Contexts(member.Tenant);
        var members = new TenantMembershipRepository(contexts, AccountLinkRoutes.Off);
        var tenantMembers = new TenantMemberService(members, TimeProvider.System);
        return new PasskeyController(
            Mock.Of<IPasskeyService>(),
            new SignInCompletion(
                Mock.Of<ITotpService>(), tenantMembers, Mock.Of<ISessionService>(), Mock.Of<ISubjectService>(),
                Mock.Of<IAuthAuditService>()),
            PasskeyEnrolments.NotReached(),
            devices ?? Mock.Of<ITrustedDeviceService>(),
            Codes(contexts),
            new RecoverySession(
                session ?? contexts, LoginCodes(), tenantMembers, Options.Create(new OidcOptions()),
                Mock.Of<IPendingIdentityLinkRepository>(), NullLogger<RecoverySession>.Instance),
            Mock.Of<ISubjectService>(), Mock.Of<IAuthAuditService>(),
            SettableTenantAccessor.Resolved(member.Tenant), Mock.Of<ITenantService>(),
            new SubjectRepository(contexts, AccountLinkRoutes.Off, time: TimeProvider.System),
            new TenantRepository(contexts), members, claim ?? contexts,
            Options.Create(new OidcOptions()), NullLogger<PasskeyController>.Instance, TimeProvider.System)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() },
        };
    }

    private static Task<ActionResult<RecoveryVerifyResponse>> VerifyAsync(PasskeyController controller, Member member) =>
        controller.RecoveryVerify(new RecoveryVerifyRequest { Username = member.Username, Code = member.Codes[0] });

    private Task<int> LiveCodesAsync(Member member) => Codes(Contexts(member.Tenant)).GetRemainingCountAsync(member.Subject);

    private static int SessionCookies(PasskeyController controller) =>
        controller.Response.Headers.SetCookie.Count(c => c!.StartsWith($"{RecoverySession.CookieName}=", StringComparison.Ordinal));

    private static INocturneDbContextFactory Unavailable()
    {
        var failing = new Mock<INocturneDbContextFactory>();
        failing.Setup(f => f.CreateAsync(It.IsAny<CancellationToken>())).ThrowsAsync(new NpgsqlException("database unavailable"));
        return failing.Object;
    }

    [Fact]
    public async Task Of_codes_made_twice_at_once_one_set_stands()
    {
        var member = await SeedMemberAsync();

        await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Codes(Contexts(member.Tenant)).GenerateCodesAsync(member.Subject)));

        (await LiveCodesAsync(member)).Should().Be(member.Codes.Count);
    }

    [Fact]
    public async Task Of_first_codes_made_twice_at_once_the_ones_shown_are_the_ones_stored()
    {
        var member = await SeedMemberAsync();
        await using (var db = await Contexts(member.Tenant).CreateAsync(Ct))
            await db.RecoveryCodes.Where(c => c.SubjectId == member.Subject).ExecuteDeleteAsync(Ct);

        var made = await Task.WhenAll(
            Enumerable.Range(0, 4).Select(_ => Codes(Contexts(member.Tenant)).GenerateFirstCodesAsync(member.Subject)));

        var shown = made.OfType<List<string>>().Should().ContainSingle().Which;
        (await VerifyAsync(Controller(member), member with { Codes = shown })).Result.Should().BeOfType<OkObjectResult>();
    }

    [Fact]
    public async Task A_members_own_code_buys_a_session_and_is_spent()
    {
        var member = await SeedMemberAsync();
        var controller = Controller(member);

        var result = await VerifyAsync(controller, member);

        var body = result.Result.Should().BeOfType<OkObjectResult>().Which.Value.Should().BeOfType<RecoveryVerifyResponse>().Which;
        body.RemainingCodes.Should().Be(member.Codes.Count - 1);
        SessionCookies(controller).Should().Be(1);
        (await VerifyAsync(Controller(member), member)).Result.Should().BeOfType<ObjectResult>()
            .Which.StatusCode.Should().Be(400, "a code is spent once");
    }

    [Fact]
    public async Task A_members_own_code_stays_live_when_the_session_cannot_start()
    {
        var member = await SeedMemberAsync();
        var controller = Controller(member, session: Unavailable());

        var verifying = () => VerifyAsync(controller, member);

        await verifying.Should().ThrowAsync<NpgsqlException>();
        (await LiveCodesAsync(member)).Should().Be(member.Codes.Count);
        SessionCookies(controller).Should().Be(0);
        (await VerifyAsync(Controller(member), member)).Result.Should().BeOfType<OkObjectResult>("the same code still works");
    }

    [Fact]
    public async Task A_members_own_code_stays_live_when_the_trusted_devices_cannot_be_forgotten()
    {
        var member = await SeedMemberAsync();
        var devices = new Mock<ITrustedDeviceService>();
        devices.Setup(d => d.RevokeAllAsync(member.Subject, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new NpgsqlException("database unavailable"));

        var verifying = () => VerifyAsync(Controller(member, devices: devices.Object), member);

        await verifying.Should().ThrowAsync<NpgsqlException>();
        (await LiveCodesAsync(member)).Should().Be(member.Codes.Count);
    }

    [Theory]
    [InlineData(TransactionFault.SaveChanges)]
    [InlineData(TransactionFault.BeforeCommit)]
    public async Task A_members_own_code_stays_live_when_the_session_cannot_be_stored(TransactionFault at)
    {
        var member = await SeedMemberAsync();
        var fault = new FirstTransactionFault(at);
        var controller = Controller(member, session: Failing(member.Tenant, fault));

        var verifying = () => VerifyAsync(controller, member);

        await verifying.Should().ThrowAsync<TransientFault>();
        fault.Fired.Should().BeTrue();
        (await LiveCodesAsync(member)).Should().Be(member.Codes.Count);
        SessionCookies(controller).Should().Be(0);
    }

    [Theory]
    [InlineData(TransactionFault.BeforeCommit)]
    [InlineData(TransactionFault.AfterCommit)]
    public async Task A_spend_whose_commit_reports_failure_spends_one_code_and_hands_over_a_live_session(TransactionFault at)
    {
        var member = await SeedMemberAsync();
        var fault = new FirstTransactionFault(at);
        var controller = Controller(member, session: Contexts(member.Tenant, fault));

        (await VerifyAsync(controller, member)).Result.Should().BeOfType<OkObjectResult>();

        fault.Fired.Should().BeTrue();
        (await LiveCodesAsync(member)).Should().Be(member.Codes.Count - 1);
        (await IsLiveSessionAsync(member, controller)).Should().BeTrue();
    }

    [Fact]
    public async Task Of_two_presentations_of_one_code_at_once_one_gets_a_session_that_stays_live()
    {
        var member = await SeedMemberAsync();
        PasskeyController? other = null;
        var beforeTheSpend = new BeforeStatement(
            BeforeStatement.UpdateOf("recovery_codes"), 1,
            async () =>
            {
                other = Controller(member);
                (await VerifyAsync(other, member)).Result.Should().BeOfType<OkObjectResult>();
            });
        var late = Controller(member, session: Contexts(member.Tenant, beforeTheSpend));

        (await VerifyAsync(late, member)).Result.Should().BeOfType<ObjectResult>().Which.StatusCode.Should().Be(400);

        SessionCookies(late).Should().Be(0);
        (await IsLiveSessionAsync(member, other!)).Should().BeTrue();
        (await LiveCodesAsync(member)).Should().Be(member.Codes.Count - 1);
    }

    private async Task<bool> IsLiveSessionAsync(Member member, PasskeyController controller)
    {
        var code = controller.Response.Headers.SetCookie.Single()!.Split(';')[0][(RecoverySession.CookieName.Length + 1)..];
        await using var db = await Contexts(member.Tenant).CreateAsync(Ct);
        return await LoginCodes().FindLiveAsync(db, code, [LoginCodePurpose.RecoverySession]) is not null;
    }

    private async Task<string> EmailedLinkAsync(Member member)
    {
        await using (var db = await Contexts(member.Tenant).CreateAsync(Ct))
        {
            var subject = await db.Subjects.SingleAsync(s => s.Id == member.Subject, Ct);
            subject.SetEmail(LoginCodeIssuing.Address);
            subject.ConfirmEmail(LoginCodeIssuing.Address, DateTime.UtcNow);
            await db.SaveChangesAsync(Ct);
        }

        await using var issuing = await Contexts(member.Tenant).CreateAsync(Ct);
        return await LoginCodes().IssueAnyAsync(issuing, member.Subject, LoginCodePurpose.EmailRecovery);
    }

    private Task<ActionResult<RecoveryModeRedeemResponse>> RedeemAsync(PasskeyController controller, Member member, string code) =>
        controller.RecoveryModeRedeem(
            new RecoveryModeRedeemRequest { Code = code },
            LoginCodes(),
            new MemberRecoveryEligibility(
                new TenantMemberService(new TenantMembershipRepository(Contexts(member.Tenant), AccountLinkRoutes.Off), TimeProvider.System),
                new TeamRepository(Contexts(member.Tenant)),
                AccountLinkRoutes.Off));

    [Fact]
    public async Task A_redeemed_link_cancels_the_members_own_codes()
    {
        var member = await SeedMemberAsync();
        var code = await EmailedLinkAsync(member);

        (await RedeemAsync(Controller(member), member, code)).Result.Should().BeOfType<OkObjectResult>();

        (await LiveCodesAsync(member)).Should().Be(0);
        (await Codes(Contexts(member.Tenant)).WereCodesResetAsync(member.Subject)).Should().BeTrue();
    }

    [Fact]
    public async Task A_claim_that_fails_after_it_cancelled_the_members_own_codes_leaves_them_and_the_link_live()
    {
        var member = await SeedMemberAsync();
        var code = await EmailedLinkAsync(member);
        var fault = new FirstTransactionFault(TransactionFault.BeforeCommit);
        var controller = Controller(member, claim: Failing(member.Tenant, fault));

        var redeeming = () => RedeemAsync(controller, member, code);

        await redeeming.Should().ThrowAsync<TransientFault>();
        fault.Fired.Should().BeTrue();
        (await LiveCodesAsync(member)).Should().Be(member.Codes.Count);
        SessionCookies(controller).Should().Be(0);
        await using var db = await Contexts(member.Tenant).CreateAsync(Ct);
        (await LoginCodes().FindLiveAsync(db, code, [LoginCodePurpose.EmailRecovery])).Should().NotBeNull();
    }
}
