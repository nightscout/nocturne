using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using Moq;
using Nocturne.API.Configuration;
using Nocturne.API.Controllers.V4;
using Nocturne.API.Multitenancy;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models.Authorization;
using Xunit;

namespace Nocturne.API.Tests.Controllers.V4;

[Trait("Category", "Unit")]
public class PlatformControllerTests
{
    [Theory]
    [InlineData(AuthType.SessionCookie, true)]
    [InlineData(AuthType.OAuthAccessToken, false)]
    [InlineData(AuthType.DirectGrant, false)]
    [InlineData(AuthType.PlatformAccess, false)]
    public async Task ACredentialIssuedForOneTenantListsOnlyThatTenant(AuthType authType, bool listsAll)
    {
        var subject = Guid.CreateVersion7();
        var own = Tenant();
        var other = Tenant();
        var tenants = new Mock<ITenantService>();
        tenants.Setup(t => t.GetTenantsForSubjectAsync(subject, It.IsAny<CancellationToken>())).ReturnsAsync([other, own]);
        var http = new DefaultHttpContext();
        http.Items["AuthContext"] = new AuthContext
        {
            IsAuthenticated = true, AuthType = authType, SubjectId = subject, TenantId = own.Id,
        };
        var controller = new PlatformController(
            tenants.Object, Options.Create(new OperatorConfiguration()), Options.Create(new BaseDomainOptions()))
        {
            ControllerContext = new ControllerContext { HttpContext = http },
        };

        var listed = (await controller.GetTenants(CancellationToken.None))
            .Should().BeOfType<OkObjectResult>().Which.Value.Should().BeAssignableTo<IEnumerable<TenantDto>>().Subject;

        listed.Select(t => t.Id).Should().Equal(listsAll ? [other.Id, own.Id] : [own.Id]);
    }

    private static TenantDto Tenant() => new(Guid.CreateVersion7(), "site", "Site", true, DateTime.UtcNow);
}
