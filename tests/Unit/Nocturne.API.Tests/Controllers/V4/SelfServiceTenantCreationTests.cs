using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using Moq;
using Nocturne.API.Reports;
using Nocturne.API.Configuration;
using Nocturne.API.Controllers.V4;
using Nocturne.API.Controllers.V4.Identity;
using Nocturne.API.Controllers.V4.PlatformAdmin;
using Nocturne.API.Multitenancy;
using Nocturne.API.Services.Identity;
using Nocturne.API.Tests.Infrastructure;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models.Authorization;
using Xunit;

namespace Nocturne.API.Tests.Controllers.V4;

/// <summary>
/// Both tenantless tenant-creation endpoints are bare <c>[Authorize]</c>, so any subject that
/// reached an authenticated state — including one who only accepted an invite to someone else's
/// tenant — reaches them. <c>OperatorConfiguration.AllowSelfServiceCreation</c> is the only gate,
/// so it must be honoured by BOTH and must fail closed. Operators that gate tenant creation behind
/// billing set <c>Operator__AllowSelfServiceCreation=false</c>.
/// </summary>
public class SelfServiceTenantCreationTests
{
    private static ControllerContext AuthenticatedContext()
    {
        var httpContext = new DefaultHttpContext();
        httpContext.Items["AuthContext"] = new AuthContext
        {
            IsAuthenticated = true,
            SubjectId = Guid.NewGuid(),
        };
        return new ControllerContext { HttpContext = httpContext };
    }

    private static PlatformController Platform(bool allowSelfService)
    {
        var tenantService = new Mock<ITenantService>(MockBehavior.Strict);
        return new PlatformController(
            tenantService.Object,
            Options.Create(new OperatorConfiguration { AllowSelfServiceCreation = allowSelfService }),
            Options.Create(new BaseDomainOptions()))
        {
            ControllerContext = AuthenticatedContext(),
        };
    }

    private static MyTenantsController MyTenants(bool allowSelfService)
    {
        var tenantService = new Mock<ITenantService>(MockBehavior.Strict);
        var overviewService = new Mock<ITenantOverviewService>(MockBehavior.Strict);
        return new MyTenantsController(
            tenantService.Object,
            overviewService.Object,
            new Mock<IFlagRuleCatalogue>(MockBehavior.Strict).Object,
            Options.Create(new OperatorConfiguration { AllowSelfServiceCreation = allowSelfService }))
        {
            ControllerContext = AuthenticatedContext(),
        };
    }

    [Fact]
    public async Task PlatformTenantCreation_IsForbiddenWhenSelfServiceIsDisabled()
    {
        // MockBehavior.Strict on ITenantService also proves the deny happens before any
        // slug validation or tenant write is attempted.
        var result = await Platform(allowSelfService: false)
            .CreateTenant(new CreatePlatformTenantRequest("mine", "Mine"), default);

        result.Should().BeOfType<ForbidResult>();
    }

    [Fact]
    public async Task MyTenantsCreation_IsForbiddenWhenSelfServiceIsDisabled()
    {
        var result = await MyTenants(allowSelfService: false)
            .CreateTenant(new CreateMyTenantRequest("mine", "Mine"), default);

        result.Should().BeOfType<ForbidResult>();
    }

    [Fact]
    public void SelfServiceCreation_DefaultsToEnabledForSelfHosters()
    {
        // Nocturne is self-hosted by individuals, for whom creating their own tenant IS the
        // expected flow. SaaS operators turn it off via configuration.
        new OperatorConfiguration().AllowSelfServiceCreation.Should().BeTrue();
    }

    [Fact]
    public void OperatorSectionName_IsTheRootLevelSectionTheEnvVarDependsOn()
    {
        // Operator__AllowSelfServiceCreation=false is the documented deployment override, which is
        // only correct while the bound section stays a single root-level "Operator".
        OperatorConfiguration.SectionName.Should().Be("Operator");
    }

    private static readonly TenantCreatedDto Made = new(Guid.NewGuid(), "mine", "Mine", true, default);

    /// <summary>The administrator's endpoint, called with a session or with the instance key.</summary>
    private static Task<IActionResult> CreateAsAdmin(Mock<ITenantService> tenants, bool withInstanceKey, bool allowSelfService)
    {
        var context = AuthenticatedContext();
        context.HttpContext.RequestServices = TestRequestServices.Build(clamped: false, also: s => s.AddActiveSubjects());
        if (withInstanceKey)
        {
            context.HttpContext.Items["AuthContext"] =
                new AuthContext { IsAuthenticated = true, IsPlatformAdmin = true, AuthType = AuthType.InstanceKey };
        }

        return new TenantController(tenants.Object, Mock.Of<ITenantRoleService>()) { ControllerContext = context }
            .Create(
                new CreateTenantRequest("mine", "Mine"),
                Options.Create(new OperatorConfiguration { AllowSelfServiceCreation = allowSelfService }), default);
    }

    [Fact]
    public async Task AdminTenantCreation_ByASignedInPerson_IsForbiddenWhenSelfServiceIsDisabled()
    {
        var tenants = new Mock<ITenantService>(MockBehavior.Strict);

        (await CreateAsAdmin(tenants, withInstanceKey: false, allowSelfService: false)).Should().BeOfType<ForbidResult>();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AdminTenantCreation_ByASignedInPerson_MakesOnlyAValidSlug_AndThemItsOwner(bool valid)
    {
        var tenants = new Mock<ITenantService>(MockBehavior.Strict);
        tenants.Setup(t => t.ValidateSlugAsync("mine", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SlugValidationResult(valid, valid ? null : "This name is reserved"));
        tenants.Setup(t => t.CreateAsync("mine", "Mine", It.IsAny<Guid>(), It.IsAny<CancellationToken>())).ReturnsAsync(Made);

        var result = await CreateAsAdmin(tenants, withInstanceKey: false, allowSelfService: true);

        if (valid)
            result.Should().BeOfType<CreatedAtActionResult>();
        else
            result.Should().BeOfType<ObjectResult>().Which.StatusCode.Should().Be(400);
        tenants.Verify(
            t => t.CreateAsync("mine", "Mine", It.IsAny<Guid>(), It.IsAny<CancellationToken>()), valid ? Times.Once() : Times.Never());
    }

    [Fact]
    public async Task AdminTenantCreation_WithTheInstanceKey_IsHeldToNeither()
    {
        var tenants = new Mock<ITenantService>(MockBehavior.Strict);
        tenants.Setup(t => t.CreateWithoutOwnerAsync("mine", "Mine", It.IsAny<CancellationToken>())).ReturnsAsync(Made);

        (await CreateAsAdmin(tenants, withInstanceKey: true, allowSelfService: false)).Should().BeOfType<CreatedAtActionResult>();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TheListedTenants_SayWhichTheCallerManages(bool withInstanceKey)
    {
        var (owned, member, other) = (Dto("owned"), Dto("member"), Dto("other"));
        var tenants = new Mock<ITenantService>();
        tenants.Setup(t => t.GetAllAsync(It.IsAny<CancellationToken>())).ReturnsAsync([owned, member, other]);
        tenants.Setup(t => t.GetTenantsForSubjectAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>())).ReturnsAsync([owned, member]);
        tenants.Setup(t => t.IsOwnerAsync(owned.Id, It.IsAny<Guid>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
        var context = AuthenticatedContext();
        if (withInstanceKey)
        {
            context.HttpContext.Items["AuthContext"] =
                new AuthContext { IsAuthenticated = true, IsPlatformAdmin = true, AuthType = AuthType.InstanceKey };
        }

        var listed = await new TenantController(tenants.Object, Mock.Of<ITenantRoleService>()) { ControllerContext = context }
            .GetAll(default);

        listed.Should().BeOfType<OkObjectResult>().Which.Value.Should().BeOfType<List<ListedTenantDto>>()
            .Which.Select(t => (t.Slug, t.CanManage)).Should().Equal(
                ("owned", true), ("member", withInstanceKey), ("other", withInstanceKey));
    }

    private static TenantDto Dto(string slug) => new(Guid.NewGuid(), slug, slug, true, default);
}
