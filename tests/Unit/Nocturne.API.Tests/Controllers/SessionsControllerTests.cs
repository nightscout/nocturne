using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Nocturne.API.Authorization;
using Nocturne.API.Controllers.V4.Identity;
using Nocturne.Core.Contracts.Auth;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.Configuration;
using Xunit;

namespace Nocturne.API.Tests.Controllers;

[Trait("Category", "Unit")]
public class SessionsControllerTests
{
    private const string Own = "own-session";
    private const string Other = "other-session";

    private readonly Guid _subject = Guid.CreateVersion7();
    private readonly Mock<IRefreshTokenService> _sessions = new();

    private SessionsController Controller(bool handedOff)
    {
        _sessions
            .Setup(s => s.RevokeSessionForSubjectAsync(_subject, It.IsAny<string>(), It.IsAny<string>()))
            .ReturnsAsync(1);
        return new SessionsController(
            _sessions.Object, Mock.Of<IAuthAuditService>(), Options.Create(new OidcOptions()), NullLogger<SessionsController>.Instance)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    RequestServices = new ServiceCollection().AddLogging().AddMvcCore().Services.BuildServiceProvider(),
                    Items =
                    {
                        ["AuthContext"] = new AuthContext
                        {
                            IsAuthenticated = true,
                            AuthType = AuthType.SessionCookie,
                            SubjectId = _subject,
                            SessionId = Own,
                            IsHandedOff = handedOff,
                        },
                    },
                },
            },
        };
    }

    private static void AsksForASignIn(IActionResult? result) =>
        result.Should().BeOfType<ObjectResult>().Which.Value.Should().BeOfType<ProblemDetails>()
            .Which.Extensions["code"].Should().Be(RequireInteractiveSessionAttribute.SignInRequiredCode);

    [Theory]
    [InlineData(false, Other)]
    [InlineData(false, Own)]
    [InlineData(true, Own)]
    public async Task ASessionEndsItselfAndASignInEndsAnyOfThePersons(bool handedOff, string session)
    {
        (await Controller(handedOff).Revoke(session, CancellationToken.None)).Should().BeOfType<NoContentResult>();
    }

    [Fact]
    public async Task ASessionFromASignInLinkEndsNoOtherSession()
    {
        AsksForASignIn(await Controller(handedOff: true).Revoke(Other, CancellationToken.None));
        AsksForASignIn((await Controller(handedOff: true).RevokeOthers()).Result);

        _sessions.Verify(s => s.RevokeSessionForSubjectAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<string>()), Times.Never);
        _sessions.Verify(
            s => s.EndOthersForSubjectAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<string>()), Times.Never);
    }

    [Fact]
    public async Task ASessionFromASignInLinkListsTheOthers()
    {
        _sessions.Setup(s => s.GetActiveSessionsForSubjectAsync(_subject)).ReturnsAsync([]);

        (await Controller(handedOff: true).List(CancellationToken.None)).Result.Should().BeOfType<OkObjectResult>();
    }
}
