using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Nocturne.API.Controllers.Authentication;
using Nocturne.API.Extensions;
using Nocturne.API.Multitenancy;
using Nocturne.API.Services.Auth;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.Configuration;
using Nocturne.Infrastructure.Data.Services;
using Xunit;

namespace Nocturne.API.Tests.Controllers;

/// <summary>
/// A provider that cannot start a sign-in answers a fixed problem. The exception's text can hold the
/// provider's configured name or an error body from its discovery document, so it never reaches the
/// caller.
/// </summary>
public class OidcControllerProviderFailureTests
{
    private const string Leak = "Discovery failed for https://idp.example/.well-known?client_secret=hunter2";

    private readonly Mock<IOidcAuthService> _authService = new();
    private readonly OidcController _controller;

    public OidcControllerProviderFailureTests()
    {
        var options = new OidcOptions
        {
            Cookie = new CookieSettings
            {
                LinkStateCookieName = ".Nocturne.OidcLinkState",
                AccessTokenName = ".Nocturne.AccessToken",
                RefreshTokenName = ".Nocturne.RefreshToken",
                StateCookieName = ".Nocturne.OidcState",
                Secure = true,
                Path = "/",
            },
        };

        _controller = new OidcController(
            _authService.Object,
            new Mock<IOidcProviderService>().Object,
            new Mock<ISubjectService>().Object,
            new Mock<IAuthAuditService>().Object,
            new Mock<ITenantMemberService>().Object,
            new RecoverySession(new Mock<INocturneDbContextFactory>().Object, new Mock<ILoginCodeService>().Object, new Mock<ITenantMemberService>().Object, Options.Create(new OidcOptions()), Mock.Of<IPendingIdentityLinkRepository>(), NullLogger<RecoverySession>.Instance),
            Options.Create(options),
            Options.Create(new BaseDomainOptions { BaseDomain = "cgm.example.com" }),
            NullLogger<OidcController>.Instance)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() },
        };
    }

    [Fact]
    public async Task Login_WhenTheProviderCannotStartASignIn_IsAFixed400ThatCarriesNoExceptionText()
    {
        _authService
            .Setup(s => s.GenerateAuthorizationUrlAsync(It.IsAny<Guid?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>()))
            .ThrowsAsync(new InvalidOperationException(Leak));

        var result = await _controller.Login();

        var problem = result.Should().BeOfType<ObjectResult>().Subject.Value.Should().BeOfType<ProblemDetails>().Subject;
        problem.Status.Should().Be(StatusCodes.Status400BadRequest);
        problem.Title.Should().Be("Bad Request");
        problem.Detail.Should().Be("This provider is not available.");
        problem.Extensions[ProblemCodeExtensions.CodeExtension].Should().Be("provider_error");
        System.Text.Json.JsonSerializer.Serialize(problem).Should().NotContain("hunter2").And.NotContain("idp.example");
    }
}
