using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.API.Controllers.Authentication;
using Nocturne.API.Models.OAuth;
using Nocturne.Core.Contracts.Auth;
using Xunit;

namespace Nocturne.API.Tests.Authorization;

[Trait("Category", "Unit")]
[Trait("Category", "OAuth")]
public class OAuthControllerDeviceAuthorizationTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("chrome-extension://mhjenjoadnjghlpcjoahnbkaichdmbpj")]
    [InlineData("https://elsewhere.example")]
    public async Task TheApprovalPageIsOnThisSiteWhateverOriginTheCallerSends(string? origin)
    {
        var clients = new Mock<IOAuthClientService>();
        clients
            .Setup(s => s.GetClientAsync("client", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new OAuthClientInfo { ClientId = "client" });
        var codes = new Mock<IOAuthDeviceCodeService>();
        codes
            .Setup(s => s.CreateDeviceCodeAsync("client", It.IsAny<IEnumerable<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new DeviceCodeResult { DeviceCode = "dc", UserCode = "ABCD-EFGH", ExpiresIn = 1800, Interval = 5 });

        var http = new DefaultHttpContext();
        http.Request.Scheme = "https";
        http.Request.Host = new HostString("dev.nocturne.test");
        if (origin is not null) http.Request.Headers.Origin = origin;

        var controller = new OAuthController(
            clients.Object,
            Mock.Of<IOAuthGrantService>(),
            Mock.Of<IOAuthTokenService>(),
            codes.Object,
            Mock.Of<ISubjectService>(),
            Mock.Of<IJwtService>(),
            Mock.Of<IOAuthTokenRevocationCache>(),
            NullLogger<OAuthController>.Instance
        )
        {
            ControllerContext = new ControllerContext { HttpContext = http },
        };

        var result = await controller.DeviceAuthorization("client", "glucose.read");

        var body = result.Result.Should().BeOfType<OkObjectResult>().Subject
            .Value.Should().BeOfType<OAuthDeviceAuthorizationResponse>().Subject;
        body.VerificationUri.Should().Be("https://dev.nocturne.test/oauth/device");
        body.VerificationUriComplete.Should().Be("https://dev.nocturne.test/oauth/device?user_code=ABCD-EFGH");
    }
}
