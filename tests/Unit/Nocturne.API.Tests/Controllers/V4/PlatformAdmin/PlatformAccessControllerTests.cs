using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Nocturne.API.Controllers.V4.PlatformAdmin;
using Nocturne.API.Multitenancy;
using Nocturne.API.Tests.Infrastructure;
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
        var adminId = Guid.CreateVersion7();
        var target = new TenantRecord(
            Guid.CreateVersion7(), "acme", "Acme", true, false, false, false, null, null, null, null, null,
            null, null, null, null, null, null, DateTime.UtcNow, DateTime.UtcNow, null);
        var tenants = new Mock<ITenantRepository>();
        tenants.Setup(t => t.FindBySlugAsync("acme", It.IsAny<CancellationToken>())).ReturnsAsync(target);
        var jwt = new Mock<IJwtService>();
        jwt.Setup(j => j.GenerateAccessToken(
                It.IsAny<SubjectInfo>(), It.IsAny<IEnumerable<string>>(), It.IsAny<IEnumerable<string>>(),
                It.IsAny<IEnumerable<string>>(), It.IsAny<string?>(), It.IsAny<bool>(), It.IsAny<Guid?>(),
                It.IsAny<TimeSpan?>(), It.IsAny<bool>(), It.IsAny<Guid?>()))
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
            AuthType = AuthType.SessionCookie,
            SessionId = LiveSession.Id,
            SubjectId = adminId,
            IsPlatformAdmin = true,
        };
        var controller = new PlatformAccessController(
            tenants.Object,
            jwt.Object,
            Mock.Of<IAuthAuditService>(),
            Options.Create(new OidcOptions()),
            Options.Create(new BaseDomainOptions { BaseDomain = baseDomain }),
            NullLogger<PlatformAccessController>.Instance)
        {
            ControllerContext = new ControllerContext { HttpContext = http },
        };

        var result = await controller.Access("acme", CancellationToken.None);

        result.Should().BeOfType<RedirectResult>().Which.Url.Should().Be(expectedUrl);
    }
}
