using FluentAssertions;
using Nocturne.API.Controllers.V4.DevOnly;
using Nocturne.API.Multitenancy;
using Xunit;

namespace Nocturne.API.Tests.Controllers.V4.DevOnly;

[Trait("Category", "Unit")]
public sealed class DevAdminLoginLinkTests
{
    [Fact]
    public void The_login_link_is_the_tenant_origin_with_the_dev_login_path()
    {
        var origin = new BaseDomainOptions { BaseDomain = "nocturne.localhost:1612" }.TenantOrigin("dev");

        DevAdminController.LoginLink(origin)
            .Should().Be("https://dev.nocturne.localhost:1612/api/v4/dev-only/auth/login?redirect=%2F");
    }

    [Fact]
    public void No_base_domain_gives_no_login_link()
    {
        DevAdminController.LoginLink(new BaseDomainOptions { BaseDomain = "" }.TenantOrigin("dev"))
            .Should().BeNull();
    }
}
