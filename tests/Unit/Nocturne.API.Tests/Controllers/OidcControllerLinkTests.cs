using Nocturne.Infrastructure.Data.Services;
using Nocturne.API.Services.Auth;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Nocturne.API.Authorization;
using Nocturne.API.Controllers.Authentication;
using Nocturne.API.Multitenancy;
using Nocturne.API.Tests.Infrastructure;
using Nocturne.Core.Contracts.Auth;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.Configuration;
using Xunit;

namespace Nocturne.API.Tests.Controllers;

public class OidcControllerLinkTests
{
    private readonly Mock<IOidcAuthService> _authService = new();
    private readonly Mock<IOidcProviderService> _providerService = new();
    private readonly Mock<ISubjectService> _subjectService = new();
    private readonly Mock<IAuthAuditService> _auditService = new();
    private readonly Mock<ITenantMemberService> _tenantMemberService = new();
    private readonly OidcOptions _options;
    private readonly OidcController _controller;

    public OidcControllerLinkTests()
    {
        _options = new OidcOptions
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
        _subjectService.Setup(s => s.GetRelayPasskeyStandingAsync(It.IsAny<Guid>())).ReturnsAsync(RelayPasskeyStanding.None);
        _controller = new OidcController(
            _authService.Object,
            _providerService.Object,
            _subjectService.Object,
            _auditService.Object,
            _tenantMemberService.Object,
            new RecoverySession(new Mock<INocturneDbContextFactory>().Object, new Mock<ILoginCodeService>().Object, new Mock<ITenantMemberService>().Object, Options.Create(new OidcOptions()), Mock.Of<IPendingIdentityLinkRepository>(), NullLogger<RecoverySession>.Instance),
            Options.Create(_options),
            Options.Create(new BaseDomainOptions { BaseDomain = "nocturne.example.com" }),
            NullLogger<OidcController>.Instance);

        _controller.ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext
            {
                RequestServices = TestRequestServices.Build(clamped: false, s => s.AddActiveSubjects()),
            },
        };
    }

    private void SetAuthenticated(Guid subjectId, string sessionId = LiveSession.Id)
    {
        _controller.HttpContext.Items["AuthContext"] = new AuthContext
        {
            IsAuthenticated = true,
            AuthType = AuthType.SessionCookie,
            SubjectId = subjectId,
            SessionId = sessionId,
        };
    }

    private void SetRequestCookie(string name, string value)
    {
        _controller.HttpContext.Request.Headers["Cookie"] = $"{name}={value}";
    }

    // -- Link --------------------------------------------------------------------

    [Fact]
    [Trait("Category", "Unit")]
    public async Task Link_WhenUnauthenticated_Returns401()
    {
        var result = await _controller.Link(Guid.NewGuid(), null);
        result.Should().BeOfType<UnauthorizedObjectResult>();
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task Link_WhenAuthenticated_CallsServiceAndRedirects()
    {
        var subjectId = Guid.NewGuid();
        var providerId = Guid.NewGuid();
        SetAuthenticated(subjectId);

        _authService
            .Setup(s => s.GenerateLinkAuthorizationUrlAsync(providerId, subjectId, "/settings/account", null, null))
            .ReturnsAsync(new OidcAuthorizationRequest
            {
                AuthorizationUrl = "https://idp.example/auth?x=1",
                State = "xyz-state",
                ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(5),
                ProviderId = providerId,
            });

        var result = await _controller.Link(providerId, "/settings/account");

        var redirect = result.Should().BeOfType<RedirectResult>().Subject;
        redirect.Url.Should().Be("https://idp.example/auth?x=1");

        var setCookie = _controller.HttpContext.Response.Headers["Set-Cookie"].ToString();
        setCookie.Should().Contain(_options.Cookie.LinkStateCookieName);
        setCookie.Should().Contain("xyz-state");
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task Link_FromAnEndedSession_IsChallengedAndStartsNoLink()
    {
        SetAuthenticated(Guid.NewGuid(), sessionId: "ended-session");

        var result = await _controller.Link(Guid.NewGuid(), "/settings/account");

        result.Should().BeOfType<ChallengeResult>();
        _authService.Verify(
            s => s.GenerateLinkAuthorizationUrlAsync(It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>()),
            Times.Never);
        _controller.HttpContext.Response.Headers.SetCookie.ToString()
            .Should().NotContain(_options.Cookie.LinkStateCookieName);
    }

    // -- LinkCallback ------------------------------------------------------------

    [Fact]
    [Trait("Category", "Unit")]
    public async Task LinkCallback_FromAnEndedSession_RedirectsToTheErrorPageToSignInAgainAndLinksNothing()
    {
        SetRequestCookie(_options.Cookie.LinkStateCookieName, "expected-state");
        SetAuthenticated(Guid.NewGuid(), sessionId: "ended-session");

        var result = await _controller.LinkCallback("code", "expected-state", null, null);

        result.Should().BeOfType<RedirectResult>().Which.Url.Should().Be(
            "/auth/error?error=callback_failed");
        _controller.HttpContext.Response.Headers.SetCookie.ToString()
            .Should().Contain(_options.Cookie.LinkStateCookieName, "the link state is cleared");
        _authService.Verify(
            s => s.HandleLinkCallbackAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<Guid>(),
                It.IsAny<string?>(), It.IsAny<string?>()),
            Times.Never);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task LinkCallback_WhenUnauthenticated_RedirectsToLogin()
    {
        var result = await _controller.LinkCallback("code", "state", null, null);
        var redirect = result.Should().BeOfType<RedirectResult>().Subject;
        redirect.Url.Should().Contain("/auth/login");
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task LinkCallback_MissingStateCookie_RedirectsToError()
    {
        SetAuthenticated(Guid.NewGuid());

        var result = await _controller.LinkCallback("code", "state", null, null);

        var redirect = result.Should().BeOfType<RedirectResult>().Subject;
        redirect.Url.Should().Contain("/auth/error");
        redirect.Url.Should().Contain("invalid_state");
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task LinkCallback_ServiceReturnsSuccess_RedirectsWithLinkedSuccess()
    {
        var subjectId = Guid.NewGuid();
        SetAuthenticated(subjectId);
        SetRequestCookie(_options.Cookie.LinkStateCookieName, "expected-state");

        _authService
            .Setup(s => s.HandleLinkCallbackAsync(
                "code", "expected-state", "expected-state", subjectId,
                It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>()))
            .ReturnsAsync(OidcLinkResult.Succeeded(Guid.NewGuid(), "/settings/account"));

        var result = await _controller.LinkCallback("code", "expected-state", null, null);

        var redirect = result.Should().BeOfType<RedirectResult>().Subject;
        redirect.Url.Should().Contain("/settings/account");
        redirect.Url.Should().Contain("linked=success");
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task LinkCallback_ServiceReturnsIdentityAlreadyLinked_RedirectsToError()
    {
        var subjectId = Guid.NewGuid();
        SetAuthenticated(subjectId);
        SetRequestCookie(_options.Cookie.LinkStateCookieName, "expected-state");

        _authService
            .Setup(s => s.HandleLinkCallbackAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), subjectId,
                It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>()))
            .ReturnsAsync(OidcLinkResult.Failed(AuthErrorCode.IdentityAlreadyLinked, "already linked"));

        var result = await _controller.LinkCallback("code", "state", null, null);

        var redirect = result.Should().BeOfType<RedirectResult>().Subject;
        redirect.Url.Should().Contain("/auth/error");
        redirect.Url.Should().Contain("identity_already_linked");
    }

    // -- GetLinkedIdentities -----------------------------------------------------

    [Fact]
    [Trait("Category", "Unit")]
    public async Task GetLinkedIdentities_WhenUnauthenticated_Returns401()
    {
        var result = await _controller.GetLinkedIdentities();
        result.Result.Should().BeOfType<UnauthorizedObjectResult>();
    }

    [Theory]
    [Trait("Category", "Unit")]
    [InlineData(Scope.GlucoseRead, false)]
    [InlineData(Scope.IdentityRead, true)]
    public async Task GetLinkedIdentities_AsksAnAppForTheIdentityScope(string scope, bool read)
    {
        var subjectId = Guid.NewGuid();
        _subjectService.Setup(s => s.GetLinkedOidcIdentitiesAsync(subjectId)).ReturnsAsync([]);
        _controller.HttpContext.Items["AuthContext"] = new AuthContext
        {
            IsAuthenticated = true, AuthType = AuthType.OAuthAccessToken, SubjectId = subjectId, Scopes = [scope],
        };

        var result = (await _controller.GetLinkedIdentities()).Result;

        if (read)
            result.Should().BeOfType<OkObjectResult>();
        else
            result.Should().BeOfType<ScopeForbiddenResult>().Which.Scopes.Should().Equal(Scope.IdentityRead);
    }

    [Theory]
    [Trait("Category", "Unit")]
    [InlineData(Scope.GlucoseRead, false)]
    [InlineData(Scope.IdentityRead, true)]
    public async Task GetUserInfo_HasTheAddressAndProviderForAnAppWithTheIdentityScope(string scope, bool read)
    {
        var subjectId = Guid.NewGuid();
        _authService.Setup(a => a.GetUserInfoAsync(subjectId)).ReturnsAsync(new OidcUserInfo
        {
            SubjectId = subjectId, Name = "Sam", Email = "a@x", EmailVerified = true, ProviderName = "Google",
        });
        _controller.HttpContext.Items["AuthContext"] = new AuthContext
        {
            IsAuthenticated = true, AuthType = AuthType.OAuthAccessToken, SubjectId = subjectId, Scopes = [scope],
        };

        var info = (await _controller.GetUserInfo()).Result.Should().BeOfType<OkObjectResult>()
            .Which.Value.Should().BeOfType<OidcUserInfo>().Subject;

        info.Name.Should().Be("Sam");
        (info.Email, info.EmailVerified, info.ProviderName).Should().Be(read ? ("a@x", (bool?)true, "Google") : (null, null, null));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task GetLinkedIdentities_WhenAuthenticated_ReturnsMappedDto()
    {
        var subjectId = Guid.NewGuid();
        SetAuthenticated(subjectId);

        var linked = new List<SubjectOidcIdentity>
        {
            new()
            {
                Id = Guid.NewGuid(), SubjectId = subjectId, ProviderId = Guid.NewGuid(),
                ProviderName = "Keycloak", Email = "a@x", LinkedAt = DateTime.UtcNow,
            },
            new()
            {
                Id = Guid.NewGuid(), SubjectId = subjectId, ProviderId = Guid.NewGuid(),
                ProviderName = "Google", Email = "b@x", LinkedAt = DateTime.UtcNow,
            },
        };
        _subjectService.Setup(s => s.GetLinkedOidcIdentitiesAsync(subjectId)).ReturnsAsync(linked);

        var result = await _controller.GetLinkedIdentities();

        var ok = result.Result.Should().BeOfType<OkObjectResult>().Subject;
        var payload = ok.Value.Should().BeOfType<LinkedOidcIdentitiesResponse>().Subject;
        payload.Identities.Should().HaveCount(2);
        payload.Identities.Select(i => i.ProviderName).Should().BeEquivalentTo(new[] { "Keycloak", "Google" });
    }

    [Theory]
    [Trait("Category", "Unit")]
    [InlineData(true, 0, true)]
    [InlineData(true, 1, false)]
    [InlineData(false, 0, false)]
    public async Task GetLinkedIdentities_SaysAnOwnerWithoutAPasskeyAddsOneBeforeLinkingTheRelay(
        bool owner, int passkeys, bool needsPasskey)
    {
        var subjectId = Guid.NewGuid();
        SetAuthenticated(subjectId);
        _subjectService.Setup(s => s.GetLinkedOidcIdentitiesAsync(subjectId)).ReturnsAsync([]);
        _subjectService.Setup(s => s.GetRelayPasskeyStandingAsync(subjectId))
            .ReturnsAsync(new RelayPasskeyStanding(owner, passkeys, RelayIdentities: 0, OtherIdentities: 1));

        var result = await _controller.GetLinkedIdentities();

        var payload = result.Result.Should().BeOfType<OkObjectResult>().Subject.Value
            .Should().BeOfType<LinkedOidcIdentitiesResponse>().Subject;
        payload.RelayNeedsPasskey.Should().Be(needsPasskey);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task GetLinkedIdentities_MarksTheIdentityAnOwnerWithoutAPasskeyKeepsAndTheRelayIdentityToLinkAgain()
    {
        var subjectId = Guid.NewGuid();
        SetAuthenticated(subjectId);
        var google = new SubjectOidcIdentity
        {
            Id = Guid.NewGuid(),
            SubjectId = subjectId,
            ProviderName = "Google",
            IsWorking = true,
        };
        var relay = new SubjectOidcIdentity
        {
            Id = Guid.NewGuid(),
            SubjectId = subjectId,
            ProviderName = "Nocturne Relay",
            IsWorking = true,
            IsNocturneRelay = true,
            UpstreamProvider = "github",
        };
        var stale = new SubjectOidcIdentity
        {
            Id = Guid.NewGuid(),
            SubjectId = subjectId,
            ProviderName = "Nocturne Relay",
            IsWorking = false,
            IsNocturneRelay = true,
            NeedsRelink = true,
        };
        _subjectService.Setup(s => s.GetLinkedOidcIdentitiesAsync(subjectId)).ReturnsAsync([google, relay, stale]);
        _subjectService.Setup(s => s.GetRelayPasskeyStandingAsync(subjectId))
            .ReturnsAsync(new RelayPasskeyStanding(IsOwner: true, Passkeys: 0, RelayIdentities: 1, OtherIdentities: 1));

        var result = await _controller.GetLinkedIdentities();

        var identities = result.Result.Should().BeOfType<OkObjectResult>().Subject.Value
            .Should().BeOfType<LinkedOidcIdentitiesResponse>().Subject.Identities.ToDictionary(i => i.Id);
        identities[google.Id].KeptForOwnerSignIn.Should().BeTrue();
        identities[relay.Id].KeptForOwnerSignIn.Should().BeFalse();
        identities[relay.Id].IsNocturneRelay.Should().BeTrue();
        identities[relay.Id].UpstreamProvider.Should().Be("github");
        identities[stale.Id].NeedsRelink.Should().BeTrue();
        identities[stale.Id].KeptForOwnerSignIn.Should().BeFalse();
    }

    // -- UnlinkIdentity ----------------------------------------------------------

    [Fact]
    [Trait("Category", "Unit")]
    public async Task UnlinkIdentity_WhenLastPrimaryFactor_Returns409LastFactor()
    {
        var subjectId = Guid.NewGuid();
        var identityId = Guid.NewGuid();
        SetAuthenticated(subjectId);
        _subjectService.Setup(s => s.TryRemoveOidcIdentityAsync(subjectId, identityId))
            .ReturnsAsync(FactorRemovalResult.LastPrimaryFactor);

        var result = await _controller.UnlinkIdentity(identityId);

        var objectResult = result.Should().BeOfType<ObjectResult>().Subject;
        objectResult.StatusCode.Should().Be(StatusCodes.Status409Conflict);
        var problem = objectResult.Value.Should().BeOfType<ProblemDetails>().Subject;
        problem.Detail.Should().NotBeNullOrWhiteSpace();
        problem.Extensions.Should().ContainKey("error").WhoseValue.Should().Be("last_factor");
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task UnlinkIdentity_WhenNotOwned_Returns404()
    {
        var subjectId = Guid.NewGuid();
        var identityId = Guid.NewGuid();
        SetAuthenticated(subjectId);
        _subjectService.Setup(s => s.TryRemoveOidcIdentityAsync(subjectId, identityId))
            .ReturnsAsync(FactorRemovalResult.NotFound);

        var result = await _controller.UnlinkIdentity(identityId);

        var objectResult = result.Should().BeOfType<ObjectResult>().Subject;
        objectResult.StatusCode.Should().Be(StatusCodes.Status404NotFound);
        objectResult.Value.Should().BeOfType<ProblemDetails>().Subject.Detail.Should().NotBeNullOrWhiteSpace();
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task UnlinkIdentity_HappyPath_Returns204()
    {
        var subjectId = Guid.NewGuid();
        var identityId = Guid.NewGuid();
        SetAuthenticated(subjectId);
        _subjectService.Setup(s => s.TryRemoveOidcIdentityAsync(subjectId, identityId))
            .ReturnsAsync(FactorRemovalResult.Removed);

        var result = await _controller.UnlinkIdentity(identityId);

        result.Should().BeOfType<NoContentResult>();
    }
}
