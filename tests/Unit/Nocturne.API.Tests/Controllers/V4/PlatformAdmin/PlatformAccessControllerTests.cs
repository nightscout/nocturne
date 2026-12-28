using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Nocturne.API.Controllers.V4.PlatformAdmin;
using Nocturne.API.Helpers;
using Nocturne.API.Multitenancy;
using Nocturne.API.Tests.Infrastructure;
using Nocturne.API.Tests.TestDoubles;
using Nocturne.Core.Contracts.Auth;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.Configuration;
using Nocturne.Core.Models.Identity;
using Xunit;

namespace Nocturne.API.Tests.Controllers.V4.PlatformAdmin;

[Trait("Category", "Unit")]
public sealed class PlatformAccessControllerTests
{
    [Theory]
    [InlineData("nocturne.run:8443", "https://acme.nocturne.run:8443/")]
    [InlineData("", "/")]
    public async Task The_operator_is_sent_to_the_target_sites_configured_origin(string baseDomain, string expectedUrl)
    {
        var target = Tenant(isActive: true);
        var tenants = new Mock<ITenantRepository>();
        tenants.Setup(t => t.FindBySlugAsync("acme", It.IsAny<CancellationToken>())).ReturnsAsync(target);
        var controller = Controller(tenants.Object, baseDomain);

        var result = await controller.Access("acme", CancellationToken.None);

        result.Should().BeOfType<RedirectResult>().Which.Url.Should().Be(expectedUrl);
    }

    [Fact]
    public async Task A_grant_asks_for_no_other_and_sends_the_operator_to_ask_with_their_own_session()
    {
        var tenants = new Mock<ITenantRepository>(MockBehavior.Strict);
        var controller = Controller(tenants.Object, "nocturne.run", AuthType.PlatformAccess);

        var result = await controller.Access("acme", CancellationToken.None);

        result.Should().BeOfType<RedirectResult>().Which.Url
            .Should().Be("https://nocturne.run/api/auth/platform-access?tenant=acme");
        controller.Response.Headers.SetCookie.Should().ContainSingle()
            .Which.Should().StartWith($"{new OidcOptions().Cookie.PlatformAccessName}=;");
    }

    [Theory]
    [InlineData(AuthType.DirectGrant)]
    [InlineData(AuthType.ApiKey)]
    [InlineData(AuthType.OAuthAccessToken)]
    public async Task A_credential_that_is_not_a_session_is_sent_to_sign_in(AuthType authType)
    {
        var controller = Controller(Mock.Of<ITenantRepository>(MockBehavior.Strict), "nocturne.run", authType);

        var result = await controller.Access("acme", CancellationToken.None);

        result.Should().BeOfType<RedirectResult>().Which.Url.Should().StartWith("/api/auth/oidc/login?returnUrl=");
        controller.Response.Headers.SetCookie.Should().BeEmpty();
    }

    private static TenantRecord Tenant(bool isActive) => new(
        Guid.CreateVersion7(), "acme", "Acme", isActive, false, false, false, null, null, null, null, null,
        null, null, null, null, null, null, DateTime.UtcNow, DateTime.UtcNow, null);

    private static PlatformAccessController Controller(ITenantRepository tenants, string baseDomain, AuthType authType = AuthType.SessionCookie)
    {
        var adminId = Guid.CreateVersion7();
        var jwt = new Mock<IJwtService>();
        jwt.Setup(j => j.GenerateAccessToken(
                It.IsAny<SubjectInfo>(), It.IsAny<IEnumerable<string>>(), It.IsAny<IEnumerable<string>>(),
                It.IsAny<IEnumerable<string>>(), It.IsAny<string?>(), It.IsAny<bool>(), It.IsAny<Guid?>(),
                It.IsAny<TimeSpan?>(), It.IsAny<bool>(), It.IsAny<Guid?>(), It.IsAny<string?>()))
            .Returns("grant");
        var http = new DefaultHttpContext
        {
            RequestServices = new ServiceCollection().AddActiveSubjects().AddLiveSession().BuildServiceProvider(),
        };
        http.Request.Scheme = "http";
        http.Request.Host = new HostString("localhost", 8080);
        http.Items["AuthContext"] = new AuthContext
        {
            IsAuthenticated = true,
            AuthType = authType,
            SessionId = LiveSession.Id,
            SubjectId = adminId,
            IsPlatformAdmin = true,
        };
        return new PlatformAccessController(
            tenants,
            jwt.Object,
            Mock.Of<IAuthAuditService>(),
            Options.Create(new OidcOptions()),
            Options.Create(new BaseDomainOptions { BaseDomain = baseDomain }),
            NullLogger<PlatformAccessController>.Instance)
        {
            ControllerContext = new ControllerContext { HttpContext = http },
            ProblemDetailsFactory = new EchoingProblemDetailsFactory(),
        };
    }

    [Fact]
    public async Task An_unknown_slug_is_quoted_to_one_short_line()
    {
        var slug = new string('s', 30) + "\n" + new string('t', 470);
        var tenants = new Mock<ITenantRepository>();
        tenants.Setup(t => t.FindBySlugAsync(slug, It.IsAny<CancellationToken>())).ReturnsAsync((TenantRecord?)null);

        var result = await Controller(tenants.Object, "").Access(slug, CancellationToken.None);

        var problem = result.ShouldBeProblem(StatusCodes.Status404NotFound);
        problem.Title.Should().Be("Not Found");
        var detail = problem.Detail;
        detail.Should().Be($"No tenant is registered under the slug '{LogText.Quote(slug)}'.");
        LogText.Quote(slug).Should().HaveLength(LogText.MaxQuotedLength);
        detail.Should().NotContain("\n");
    }

    [Fact]
    public async Task A_deactivated_slug_is_quoted_to_one_short_line()
    {
        var slug = new string('s', 30) + "\n" + new string('t', 470);
        var tenants = new Mock<ITenantRepository>();
        tenants.Setup(t => t.FindBySlugAsync(slug, It.IsAny<CancellationToken>())).ReturnsAsync(Tenant(isActive: false));

        var result = await Controller(tenants.Object, "").Access(slug, CancellationToken.None);

        var problem = result.ShouldBeProblem(StatusCodes.Status403Forbidden);
        problem.Title.Should().Be("Forbidden");
        var detail = problem.Detail;
        detail.Should().Be($"Tenant '{LogText.Quote(slug)}' is deactivated.");
        detail.Should().NotContain("\n");
    }
}
