using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Nocturne.API.Services.Auth;
using Nocturne.Core.Contracts.Auth;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models.Configuration;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Tests.Shared.Infrastructure;
using Npgsql;

namespace Nocturne.API.Tests.Services.Auth;

/// <summary>
/// The enrolment exists whatever happens when the session ends, so a store that cannot void the
/// member's recovery codes, or end the identities offered to the account, is logged; a defect is not a
/// store failure and reaches the caller.
/// </summary>
[Trait("Category", "Unit")]
public class RecoverySessionEndTests
{
    private static readonly Guid SubjectId = Guid.NewGuid();

    public static TheoryData<Exception> StoreFailures => new()
    {
        new NpgsqlException("connection refused"),
        new RetryLimitExceededException("retries exhausted", new NpgsqlException("connection refused")),
        new DbUpdateException("save failed", new NpgsqlException("connection refused")),
    };

    public static TheoryData<Exception> Defects => new()
    {
        new NullReferenceException(),
        new InvalidOperationException("Database role 'postgres' bypasses Row Level Security"),
        new TimeoutException(),
    };

    [Theory]
    [MemberData(nameof(StoreFailures))]
    public async Task A_store_failure_while_voiding_is_logged_and_the_cookie_is_still_ended(Exception failure)
    {
        var (session, http) = Build(failure);

        await session.EndAsync(http, SubjectId, CancellationToken.None);

        http.Response.Headers.SetCookie.ToString().Should().Contain(RecoverySession.CookieName);
    }

    [Theory]
    [MemberData(nameof(Defects))]
    public async Task A_defect_while_voiding_reaches_the_caller(Exception defect)
    {
        var (session, http) = Build(defect);

        var act = () => session.EndAsync(http, SubjectId, CancellationToken.None);

        (await act.Should().ThrowAsync<Exception>()).Which.Should().BeSameAs(defect);
    }

    [Fact]
    public async Task Enrolling_under_a_recovery_session_ends_the_identities_offered_to_the_account()
    {
        var offers = new Mock<IPendingIdentityLinkRepository>();

        (await EnrolAsync(offers, accepted: true)).State.Should().Be(RecoveryEnrolmentState.Enrolled);

        offers.Verify(o => o.DeleteForSubjectAsync(SubjectId, CancellationToken.None), Times.Once);
    }

    [Fact]
    public async Task A_refused_enrolment_ends_none()
    {
        var offers = new Mock<IPendingIdentityLinkRepository>();

        (await EnrolAsync(offers, accepted: false)).State.Should().Be(RecoveryEnrolmentState.Refused);

        offers.VerifyNoOtherCalls();
    }

    [Theory]
    [MemberData(nameof(StoreFailures))]
    public async Task A_store_failure_while_ending_the_offers_does_not_undo_the_enrolment(Exception failure)
    {
        var offers = new Mock<IPendingIdentityLinkRepository>();
        offers.Setup(o => o.DeleteForSubjectAsync(SubjectId, It.IsAny<CancellationToken>())).ThrowsAsync(failure);

        (await EnrolAsync(offers, accepted: true)).State.Should().Be(RecoveryEnrolmentState.Enrolled);
    }

    private static async Task<RecoveryEnrolment<bool>> EnrolAsync(Mock<IPendingIdentityLinkRepository> offers, bool accepted)
    {
        var redeemed = new RedeemedLoginCode(SubjectId, LoginCodePurpose.RecoverySession);
        var loginCodes = new Mock<ILoginCodeService>();
        loginCodes
            .Setup(l => l.RedeemAsync(
                It.IsAny<NocturneDbContext>(), "code", It.IsAny<IReadOnlyCollection<LoginCodePurpose>>(),
                It.IsAny<Func<RedeemedLoginCode, CancellationToken, Task<bool>>?>(),
                It.IsAny<Func<RedeemedLoginCode, CancellationToken, Task>?>(),
                It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .Returns(async (
                NocturneDbContext _, string _, IReadOnlyCollection<LoginCodePurpose> _,
                Func<RedeemedLoginCode, CancellationToken, Task<bool>>? _,
                Func<RedeemedLoginCode, CancellationToken, Task>? withSpend, string? _, string? _, CancellationToken ct) =>
            {
                await withSpend!(redeemed, ct);
                return redeemed;
            });
        var http = new DefaultHttpContext();
        http.Request.Headers.Cookie = $"{RecoverySession.CookieName}=code";
        return await Session(loginCodes, offers.Object).EnrolAsync(
            http, (_, _) => Task.FromResult(accepted), outcome => outcome, CancellationToken.None);
    }

    private static RecoverySession Session(Mock<ILoginCodeService> loginCodes, IPendingIdentityLinkRepository offers)
    {
        var contexts = new Mock<INocturneDbContextFactory>();
        contexts
            .Setup(c => c.CreateAsync(It.IsAny<CancellationToken>()))
            .Returns(() => ValueTask.FromResult(TestDbContextFactory.CreateInMemoryContext()));
        return new RecoverySession(
            contexts.Object, loginCodes.Object, new Mock<ITenantMemberService>().Object,
            Options.Create(new OidcOptions()), offers, NullLogger<RecoverySession>.Instance);
    }

    private static (RecoverySession Session, HttpContext Http) Build(Exception voidFailure)
    {
        var loginCodes = new Mock<ILoginCodeService>();
        loginCodes
            .Setup(l => l.VoidRecoveryCodesAsync(It.IsAny<NocturneDbContext>(), SubjectId, It.IsAny<CancellationToken>()))
            .ThrowsAsync(voidFailure);
        return (Session(loginCodes, Mock.Of<IPendingIdentityLinkRepository>()), new DefaultHttpContext());
    }
}
