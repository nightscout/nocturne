using System.Reflection;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Nocturne.API.Controllers.Authentication;
using Nocturne.API.Services.Auth;
using Nocturne.API.Multitenancy;
using Nocturne.API.Tests.Infrastructure;
using Nocturne.Core.Contracts.Auth;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models.Authorization;
using Subject = Nocturne.Core.Models.Authorization.Subject;
using Nocturne.Core.Models.Configuration;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;

namespace Nocturne.API.Tests.Controllers;

/// <summary>
/// Tests the channel a refused setup travels on: <c>detail</c> carries the
/// <see cref="TotpSetupFailure"/> value, because the generated remote wrapper forwards that field
/// and drops the rest of the body, and the web app owns the wording. A caller whose session has
/// ended is challenged and sets nothing up.
/// </summary>
public class TotpControllerSetupFailureTests
{
    private readonly Guid _callerId = Guid.CreateVersion7();
    private readonly Mock<ITotpService> _totpService = new();
    private readonly Mock<ISessionService> _sessionService = new();
    private readonly Mock<ISubjectService> _subjectService = new();
    private readonly Mock<IAuthAuditService> _auditService = new();
    private readonly SettableTenantAccessor _tenantAccessor = new();
    private readonly Mock<ITenantMemberService> _tenantMemberService = new();

    private TotpController CreateController(string sessionId = LiveSession.Id)
    {
        var httpContext = new DefaultHttpContext
        {
            RequestServices = TestRequestServices.Build(clamped: false, s => s.AddActiveSubjects()),
        };
        httpContext.Items["AuthContext"] = new AuthContext
        {
            IsAuthenticated = true,
            AuthType = AuthType.SessionCookie,
            SubjectId = _callerId,
            SessionId = sessionId,
        };

        return new TotpController(
            _totpService.Object,
            new Mock<ITrustedDeviceService>().Object,
            new Mock<IRecoveryCodeService>().Object,
            new SignInCompletion(
                _totpService.Object, _tenantMemberService.Object, _sessionService.Object,
                _subjectService.Object, _auditService.Object),
            _subjectService.Object,
            _auditService.Object,
            _tenantAccessor,
            Options.Create(new OidcOptions()),
            Options.Create(new BaseDomainOptions()),
            NullLogger<TotpController>.Instance)
        {
            ControllerContext = new ControllerContext { HttpContext = httpContext }
        };
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task Setup_FromAnEndedSession_IsChallengedAndGeneratesNoSecret()
    {
        var result = await CreateController(sessionId: "ended-session").Setup();

        result.Result.Should().BeOfType<ChallengeResult>();
        _totpService.Verify(s => s.GenerateSetupAsync(It.IsAny<Guid>(), It.IsAny<string>()), Times.Never);
        _subjectService.VerifyNoOtherCalls();
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task VerifySetup_FromAnEndedSession_IsChallengedAndStoresNoAuthenticator()
    {
        var result = await CreateController(sessionId: "ended-session").VerifySetup(new TotpVerifySetupRequest
        {
            Code = "123456",
            Label = "Label",
            ChallengeToken = "token",
        });

        result.Result.Should().BeOfType<ChallengeResult>();
        _totpService.Verify(
            s => s.CompleteSetupAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<Guid>()), Times.Never);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task VerifySetup_CompletesTheSetupForTheSignedInSubject()
    {
        _totpService
            .Setup(s => s.CompleteSetupAsync("123456", "Label", "token", _callerId))
            .ReturnsAsync(new TotpCredentialResult(Guid.CreateVersion7(), _callerId));

        var result = await CreateController().VerifySetup(new TotpVerifySetupRequest
        {
            Code = "123456",
            Label = "Label",
            ChallengeToken = "token",
        });

        result.Result.Should().BeOfType<OkObjectResult>();
        _totpService.Verify(s => s.CompleteSetupAsync("123456", "Label", "token", _callerId), Times.Once);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void VerifySetup_SharesTheEnrolmentRateLimit()
    {
        typeof(TotpController).GetMethod(nameof(TotpController.VerifySetup))!
            .GetCustomAttribute<EnableRateLimitingAttribute>()!.PolicyName.Should().Be("passkey-register");
    }

    [Theory]
    [InlineData(TotpSetupFailure.InvalidCode)]
    [InlineData(TotpSetupFailure.ChallengeUnreadable)]
    [InlineData(TotpSetupFailure.ChallengeExpired)]
    [Trait("Category", "Unit")]
    public async Task VerifySetup_WhenRefused_AnswersWithTheFailureValue(TotpSetupFailure failure)
    {
        _totpService
            .Setup(s => s.CompleteSetupAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<Guid>()))
            .ThrowsAsync(new TotpSetupException(failure));

        var controller = CreateController();
        var result = await controller.VerifySetup(new TotpVerifySetupRequest
        {
            Code = "123456",
            Label = "Label",
            ChallengeToken = "token",
        });

        var problem = result.Result.Should().BeOfType<ObjectResult>()
            .Which.Value.Should().BeOfType<ProblemDetails>().Subject;

        problem.Status.Should().Be(400);
        problem.Detail.Should().Be(failure.ToString(),
            "the web app matches this against the generated TotpSetupFailure enum");
        _auditService.Verify(a => a.LogAsync(
            AuthAuditEventType.FailedAuth, _callerId, false,
            It.IsAny<string?>(), It.IsAny<string?>(), failure.ToString(), """{"method":"totp_setup"}""",
            It.IsAny<Guid?>(), It.IsAny<AuthAuditActor?>(), It.IsAny<Guid?>()), Times.Once);
        _auditService.VerifyNoOtherCalls();
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task Setup_WithNoPrimaryFactor_AnswersWithTheFailureValue()
    {
        _subjectService
            .Setup(s => s.GetSubjectByIdAsync(It.IsAny<Guid>()))
            .ReturnsAsync(new Subject { Id = Guid.CreateVersion7(), Name = "rhys" });
        _subjectService
            .Setup(s => s.CountPrimaryAuthFactorsAsync(It.IsAny<Guid>()))
            .ReturnsAsync(0);

        var result = await CreateController().Setup();

        var problem = result.Result.Should().BeOfType<ObjectResult>()
            .Which.Value.Should().BeOfType<ProblemDetails>(
                "an anonymous body carries no detail, so nothing reaches the browser").Subject;

        problem.Status.Should().Be(400);
        problem.Detail.Should().Be(nameof(TotpSetupFailure.NoPrimaryFactor));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task Setup_WhenTheSessionNamesNoSubject_AnswersWithTheFailureValue()
    {
        _subjectService
            .Setup(s => s.GetSubjectByIdAsync(It.IsAny<Guid>()))
            .ReturnsAsync((Subject?)null);

        var result = await CreateController().Setup();

        var problem = (ProblemDetails)((ObjectResult)result.Result!).Value!;

        problem.Status.Should().Be(400);
        problem.Detail.Should().Be(nameof(TotpSetupFailure.SubjectNotFound));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task Setup_WithAPrimaryFactor_IsNotRefused()
    {
        _subjectService
            .Setup(s => s.GetSubjectByIdAsync(It.IsAny<Guid>()))
            .ReturnsAsync(new Subject { Id = Guid.CreateVersion7(), Name = "rhys" });
        _subjectService
            .Setup(s => s.CountPrimaryAuthFactorsAsync(It.IsAny<Guid>()))
            .ReturnsAsync(1);
        _totpService
            .Setup(s => s.GenerateSetupAsync(It.IsAny<Guid>(), It.IsAny<string>()))
            .ReturnsAsync(new TotpSetupResult("otpauth://totp/x", "BASE32", "challenge"));

        var result = await CreateController().Setup();

        result.Result.Should().BeOfType<OkObjectResult>();
    }

    /// <summary>
    /// A 400 the endpoint does not declare is not parsed by the generated client, which throws its
    /// own "An unexpected server error occurred." instead — so the body would never be read no
    /// matter what the controller put in it. Nothing else in CI regenerates the client to notice.
    /// </summary>
    [Theory]
    [InlineData(nameof(TotpController.Setup))]
    [InlineData(nameof(TotpController.VerifySetup))]
    [Trait("Category", "Unit")]
    public void RefusableEndpoints_DeclareTheirBadRequestBody(string action)
    {
        typeof(TotpController).GetMethod(action)!
            .GetCustomAttributes<ProducesResponseTypeAttribute>()
            .Should().Contain(
                a => a.StatusCode == 400 && a.Type == typeof(ProblemDetails),
                "an undeclared 400 reaches the user as NSwag boilerplate");
    }

    /// <summary>
    /// The exception message is a log line, not copy, so it must never be what the caller reads —
    /// which is the whole reason the failure is carried as a value.
    /// </summary>
    [Fact]
    [Trait("Category", "Unit")]
    public async Task VerifySetup_WhenRefused_DoesNotLeakTheExceptionMessage()
    {
        var thrown = new TotpSetupException(TotpSetupFailure.ChallengeExpired);
        _totpService
            .Setup(s => s.CompleteSetupAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<Guid>()))
            .ThrowsAsync(thrown);

        var controller = CreateController();
        var result = await controller.VerifySetup(new TotpVerifySetupRequest
        {
            Code = "123456",
            Label = "Label",
            ChallengeToken = "token",
        });

        var problem = (ProblemDetails)((ObjectResult)result.Result!).Value!;
        problem.Detail.Should().NotBe(thrown.Message);
    }
}
