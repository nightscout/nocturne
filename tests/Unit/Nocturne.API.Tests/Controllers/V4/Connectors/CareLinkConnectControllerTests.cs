using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.API.Controllers.V4.Connectors;
using Nocturne.API.Extensions;
using Nocturne.API.Middleware;
using Nocturne.API.Tests.Infrastructure;
using Nocturne.Connectors.CareLink.Configurations;
using Nocturne.Connectors.Core.Extensions;
using Nocturne.Core.Contracts.Auth;
using Nocturne.Core.Contracts.Connectors;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models.Authorization;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;

namespace Nocturne.API.Tests.Controllers.V4.Connectors;

/// <summary>
/// Verifies the desktop link-code mint: the token must be pinned to the caller's tenant and
/// subject, carry only the connect scope, and the link code must point at the host the user
/// actually used, which the forwarded-headers middleware has already resolved onto the request.
/// </summary>
public sealed partial class CareLinkConnectControllerTests
{
    private static readonly Guid TenantId = Guid.CreateVersion7();
    private static readonly Guid SubjectId = Guid.CreateVersion7();

    private readonly Mock<IJwtService> _jwtService = new();

    private CareLinkConnectController Build(TenantContext? tenant, AuthContext? auth)
    {
        var tenantAccessor = new SettableTenantAccessor(tenant);

        var controller = new CareLinkConnectController(
            Mock.Of<IConnectorConfigurationService>(),
            new MemoryCache(new MemoryCacheOptions()),
            tenantAccessor,
            _jwtService.Object,
            NullLoggerFactory.Instance,
            NullLogger<CareLinkConnectController>.Instance);

        var httpContext = new DefaultHttpContext { RequestServices = TestRequestServices.Build(clamped: false) };
        httpContext.Request.Scheme = "https";
        httpContext.Request.Host = new HostString("acme.nocturne.run");
        if (auth != null)
        {
            httpContext.Items["AuthContext"] = auth;
            httpContext.Items["GrantedScopes"] = new HashSet<string> { Scope.TenantSettings };
        }

        controller.ControllerContext = new ControllerContext { HttpContext = httpContext };
        return controller;
    }

    private static TenantContext Tenant() => new(TenantId, "acme", "Acme", IsActive: true, IsDemo: false);

    private static AuthContext Auth() => new()
    {
        IsAuthenticated = true,
        SubjectId = SubjectId,
        SubjectName = "Acme User",
        Email = "user@example.com",
    };

    [Fact]
    public async Task DesktopToken_mints_a_tenant_pinned_connect_scoped_token()
    {
        SubjectInfo? subject = null;
        IEnumerable<string>? scopes = null;
        IEnumerable<string>? permissions = null;
        Guid? tenantId = null;
        TimeSpan? lifetime = null;

        _jwtService
            .Setup(j => j.GenerateAccessToken(
                It.IsAny<SubjectInfo>(),
                It.IsAny<IEnumerable<string>>(),
                It.IsAny<IEnumerable<string>>(),
                It.IsAny<IEnumerable<string>>(),
                It.IsAny<string?>(),
                It.IsAny<bool>(),
                It.IsAny<Guid?>(),
                It.IsAny<TimeSpan?>(),
                It.IsAny<bool>(),
                It.IsAny<Guid?>()))
            .Callback((SubjectInfo s, IEnumerable<string> p, IEnumerable<string> _, IEnumerable<string> sc,
                string? _, bool _, Guid? t, TimeSpan? l, bool _, Guid? _, string? _) =>
            {
                subject = s;
                permissions = p;
                scopes = sc;
                tenantId = t;
                lifetime = l;
            })
            .Returns("the-token");

        var result = await Build(Tenant(), Auth()).DesktopToken(CancellationToken.None);

        var ok = result.Result.Should().BeOfType<OkObjectResult>().Subject;
        var response = ok.Value.Should().BeOfType<CareLinkDesktopTokenResponse>().Subject;

        subject!.Id.Should().Be(SubjectId);
        permissions.Should().BeEmpty();
        scopes.Should().BeEquivalentTo(["connectors:carelink:connect"]);
        tenantId.Should().Be(TenantId);
        lifetime.Should().Be(TimeSpan.FromMinutes(10));

        response.ExpiresInSeconds.Should().Be(600);
        response.LinkCode.Should().StartWith("nocturne-connect://link?server=");
        response.LinkCode.Should().Contain(Uri.EscapeDataString("https://acme.nocturne.run"));
        response.LinkCode.Should().EndWith("&token=the-token");
    }

    [Fact]
    public async Task DesktopToken_uses_the_host_and_scheme_the_pipeline_resolved()
    {
        _jwtService
            .Setup(j => j.GenerateAccessToken(
                It.IsAny<SubjectInfo>(), It.IsAny<IEnumerable<string>>(), It.IsAny<IEnumerable<string>>(),
                It.IsAny<IEnumerable<string>>(), It.IsAny<string?>(), It.IsAny<bool>(),
                It.IsAny<Guid?>(), It.IsAny<TimeSpan?>(), It.IsAny<bool>(), It.IsAny<Guid?>(), It.IsAny<string?>()))
            .Returns("t");

        var controller = Build(Tenant(), Auth());
        controller.HttpContext.Request.Host = new HostString("acme.localhost", 1612);
        controller.HttpContext.Request.Scheme = "https";
        controller.HttpContext.Request.Headers["X-Forwarded-Host"] = "nocturne-api:8080";

        var result = await controller.DesktopToken(CancellationToken.None);

        var response = (CareLinkDesktopTokenResponse)((OkObjectResult)result.Result!).Value!;
        response.LinkCode.Should().Contain(Uri.EscapeDataString("https://acme.localhost:1612"));
    }

    [Fact]
    public async Task DesktopToken_names_the_configured_site_origin_not_the_request_port()
    {
        _jwtService
            .Setup(j => j.GenerateAccessToken(
                It.IsAny<SubjectInfo>(), It.IsAny<IEnumerable<string>>(), It.IsAny<IEnumerable<string>>(),
                It.IsAny<IEnumerable<string>>(), It.IsAny<string?>(), It.IsAny<bool>(),
                It.IsAny<Guid?>(), It.IsAny<TimeSpan?>(), It.IsAny<bool>(), It.IsAny<Guid?>(), It.IsAny<string?>()))
            .Returns("t");
        var controller = Build(Tenant(), Auth());
        controller.HttpContext.RequestServices =
            TestRequestServices.Build(clamped: false, baseDomain: "nocturne.run:8443");
        controller.HttpContext.Request.Scheme = "http";
        controller.HttpContext.Request.Host = new HostString("acme.nocturne.run");
        controller.HttpContext.SetTenantContext(Tenant());

        var result = await controller.DesktopToken(CancellationToken.None);

        var response = (CareLinkDesktopTokenResponse)((OkObjectResult)result.Result!).Value!;
        response.LinkCode.Should().Contain(Uri.EscapeDataString("https://acme.nocturne.run:8443"));
    }

    [Fact]
    public async Task DesktopToken_rejects_an_unauthenticated_caller()
    {
        var result = await Build(Tenant(), auth: null).DesktopToken(CancellationToken.None);
        result.Result.Should().BeOfType<UnauthorizedResult>();
    }

    [Fact]
    public async Task DesktopToken_rejects_an_unresolved_tenant()
    {
        var result = await Build(tenant: null, Auth()).DesktopToken(CancellationToken.None);
        result.Result.Should().BeOfType<UnauthorizedResult>();
    }

    [Fact]
    public async Task DesktopToken_is_refused_to_an_inactive_caller_and_mints_nothing()
    {
        var auth = Auth();
        auth.TenantId = TenantId;
        var controller = Build(Tenant(), auth);
        new RequestMembership(SubjectId, TenantId, null) { SubjectIsInactive = true }.StoreOn(controller.HttpContext);

        var result = await controller.DesktopToken(CancellationToken.None);

        result.Result.Should().BeOfType<ChallengeResult>();
        _jwtService.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData(LiveSession.Id, false)]
    [InlineData("ended-session", true)]
    public async Task DesktopToken_is_minted_only_for_a_caller_whose_session_is_live(string sessionId, bool refused)
    {
        var auth = Auth();
        auth.TenantId = TenantId;
        auth.AuthType = AuthType.SessionCookie;
        auth.SessionId = sessionId;
        var controller = Build(Tenant(), auth);
        controller.HttpContext.RequestServices = new ServiceCollection().AddLiveSession().AddBaseDomain().BuildServiceProvider();
        new RequestMembership(SubjectId, TenantId, null).StoreOn(controller.HttpContext);
        _jwtService.Setup(j => j.GenerateAccessToken(
                It.IsAny<SubjectInfo>(), It.IsAny<IEnumerable<string>>(), It.IsAny<IEnumerable<string>>(),
                It.IsAny<IEnumerable<string>>(), It.IsAny<string?>(), It.IsAny<bool>(), It.IsAny<Guid?>(),
                It.IsAny<TimeSpan?>(), It.IsAny<bool>(), It.IsAny<Guid?>(), It.IsAny<string?>()))
            .Returns("token");

        var result = await controller.DesktopToken(CancellationToken.None);

        if (refused)
        {
            result.Result.Should().BeOfType<ChallengeResult>();
            _jwtService.VerifyNoOtherCalls();
        }
        else
        {
            result.Result.Should().BeOfType<OkObjectResult>();
        }
    }

    /// <summary>
    /// The connect flow stores credentials, but the connector also needs a username (a required
    /// setting) and the region those tokens belong to. The desktop companion has no settings form,
    /// so without this the tenant ends up with credentials and a connector that never syncs.
    /// </summary>
    [Fact]
    public void MergeSignedInAccount_AppliesAccountAndRegion_KeepingOtherSettings()
    {
        using var existing = JsonDocument.Parse(
            """{"enabled":true,"server":"US","syncIntervalMinutes":5,"username":""}""");

        using var merged = CareLinkConnectController.MergeSignedInAccount(
            existing, "EU", "carer@example.com", "AU");

        var root = merged.RootElement;
        root.GetProperty("server").GetString().Should().Be("EU",
            "the stored tokens belong to the region signed in to — a stale region sends every data "
            + "request to a host that rejects them");
        root.GetProperty("username").GetString().Should().Be("carer@example.com");
        root.GetProperty("countryCode").GetString().Should().Be("au");
        root.GetProperty("syncIntervalMinutes").GetInt32().Should().Be(5,
            "SaveConfigurationAsync replaces the whole document, so unrelated settings must survive");
        root.GetProperty("enabled").GetBoolean().Should().BeTrue();
    }

    [Fact]
    public void RouteSegment_IsTheConnectorIdTheConfigurationIsStoredUnder()
    {
        var route = typeof(CareLinkConnectController)
            .GetCustomAttributes(typeof(RouteAttribute), inherit: false)
            .Cast<RouteAttribute>()
            .Single()
            .Template;

        var connectorId = ConnectorRegistrationAttribute
            .DeclaredOn(typeof(CareLinkConnectorConfiguration))
            .ConnectorId;

        route.Split('/').Should().Contain(connectorId,
            "the connect flow writes the configuration row the settings page at this route reads");
    }

    [Fact]
    public void MergeSignedInAccount_WithNoStoredConfiguration_RecordsTheRegionAndTheName()
    {
        using var merged = CareLinkConnectController.MergeSignedInAccount(null, "EU", "carer@example.com", null);

        merged.RootElement.GetProperty("server").GetString().Should().Be("EU");
        merged.RootElement.GetProperty("username").GetString().Should().Be("carer@example.com");
        merged.RootElement.TryGetProperty("countryCode", out _).Should().BeFalse(
            "a country the profile did not report must not be invented");
    }
}
