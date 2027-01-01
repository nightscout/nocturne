using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.API.Controllers.Authentication;
using Nocturne.API.Extensions;
using Nocturne.API.Models.OAuth;
using Nocturne.API.Tests.Infrastructure;
using Nocturne.Core.Contracts.Auth;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Tests.Shared.Logging;
using Xunit;

namespace Nocturne.API.Tests.Authorization;

[Trait("Category", "Unit")]
[Trait("Category", "OAuth")]
public class OAuthControllerDeviceAuthorizationTests
{
    private static async Task<OAuthDeviceAuthorizationResponse> Authorize(
        string baseDomain, string host, string? slug, string? origin, ILogger<OAuthController>? logger = null)
    {
        var clients = new Mock<IOAuthClientService>();
        clients
            .Setup(s => s.GetClientAsync("client", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new OAuthClientInfo { ClientId = "client" });
        var codes = new Mock<IOAuthDeviceCodeService>();
        codes
            .Setup(s => s.CreateDeviceCodeAsync("client", It.IsAny<IEnumerable<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new DeviceCodeResult { DeviceCode = "dc", UserCode = "ABCD-EFGH", ExpiresIn = 1800, Interval = 5 });

        var http = new DefaultHttpContext
        {
            RequestServices = new ServiceCollection().AddBaseDomain(baseDomain).BuildServiceProvider(),
        };
        http.Request.Scheme = "https";
        http.Request.Host = new HostString(host);
        if (origin is not null) http.Request.Headers.Origin = origin;
        if (slug is not null)
            http.SetTenantContext(new TenantContext(Guid.NewGuid(), slug, slug, true, false));

        var controller = new OAuthController(
            clients.Object,
            Mock.Of<IOAuthGrantService>(),
            Mock.Of<IOAuthTokenService>(),
            codes.Object,
            Mock.Of<ISubjectService>(),
            Mock.Of<IJwtService>(),
            Mock.Of<IOAuthTokenRevocationCache>(),
            logger ?? NullLogger<OAuthController>.Instance
        )
        {
            ControllerContext = new ControllerContext { HttpContext = http },
        };

        var result = await controller.DeviceAuthorization("client", "glucose.read");

        return result.Result.Should().BeOfType<OkObjectResult>().Subject
            .Value.Should().BeOfType<OAuthDeviceAuthorizationResponse>().Subject;
    }

    [Theory]
    [InlineData("dev.nocturne.test", "dev", null, "https://dev.nocturne.test")]
    [InlineData("dev.nocturne.test", "dev", "chrome-extension://mhjenjoadnjghlpcjoahnbkaichdmbpj", "https://dev.nocturne.test")]
    [InlineData("dev.nocturne.test", "dev", "https://elsewhere.example", "https://dev.nocturne.test")]
    [InlineData("nocturne.test", "dev", "https://elsewhere.example", "https://nocturne.test")]
    public async Task TheApprovalPageNamesTheConfiguredSiteWhateverTheRequestCarries(
        string host, string slug, string? origin, string expectedOrigin)
    {
        var body = await Authorize("nocturne.test", host, slug, origin);

        body.VerificationUri.Should().Be($"{expectedOrigin}/oauth/device");
        body.VerificationUriComplete.Should().Be($"{expectedOrigin}/oauth/device?user_code=ABCD-EFGH");
    }

    [Fact]
    public async Task StartingADeviceSignIn_LogsTheClientAndNeitherOfItsCodes()
    {
        var logger = new ListLogger<OAuthController>();

        await Authorize("nocturne.test", "dev.nocturne.test", "dev", null, logger);

        logger.Text.Should().Contain("client");
        logger.Text.Should().NotContain(text => text.Contains("ABCD-EFGH") || text.Contains("dc"));
    }

    [Fact]
    public async Task ATokenRequest_WritesNoLineBreakOfTheCallerToTheLog()
    {
        var logger = new ListLogger<OAuthController>();
        var controller = new OAuthController(
            Mock.Of<IOAuthClientService>(),
            Mock.Of<IOAuthGrantService>(),
            Mock.Of<IOAuthTokenService>(),
            Mock.Of<IOAuthDeviceCodeService>(),
            Mock.Of<ISubjectService>(),
            Mock.Of<IJwtService>(),
            Mock.Of<IOAuthTokenRevocationCache>(),
            logger);

        await controller.Token(new OAuthTokenRequest { GrantType = "a\nb", ClientId = "c\nd" });

        logger.Messages.Should().Contain("OAuth token request: grant_type=a b, client_id=c d");
    }

    [Fact]
    public async Task AHostOutsideTheBaseDomainNamesTheConfiguredApex()
    {
        var body = await Authorize(
            "nocturne.localhost:1612", "localhost:1610", "dev", "http://localhost:5173");

        body.VerificationUri.Should().Be("https://nocturne.localhost:1612/oauth/device");
    }

    [Fact]
    public async Task WithNoBaseDomainTheApprovalPageIsOnTheRequestHost()
    {
        var body = await Authorize("", "dev.nocturne.test", "dev", "https://elsewhere.example");

        body.VerificationUri.Should().Be("https://dev.nocturne.test/oauth/device");
        body.VerificationUriComplete.Should().Be("https://dev.nocturne.test/oauth/device?user_code=ABCD-EFGH");
    }
}
