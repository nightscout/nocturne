using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Connections.Features;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.API.Authorization;
using Nocturne.API.Hubs;
using Nocturne.API.Services.Identity;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.Identity;
using Nocturne.Infrastructure.Data.Entities;
using Xunit;
using Nocturne.API.Tests.Infrastructure;

namespace Nocturne.API.Tests.Hubs;

/// <summary>
/// Covers <see cref="OverviewHub.Authorize"/>: the upgrade request's credential is admitted under
/// <see cref="OverviewCredential"/>, tenant membership filtering is delegated to
/// <see cref="ITenantOverviewService.GetGlucoseReadTenantsAsync"/>, and the connection joins one
/// "{tenantId}:overview" group per qualifying tenant.
/// </summary>
[Trait("Category", "Unit")]
public class OverviewHubAuthorizeTests
{
    private static readonly Guid Subject = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly Guid TenantA = Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa");
    private static readonly Guid TenantB = Guid.Parse("bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb");
    private const string ConnectionId = "conn-1";

    private sealed class TestHttpContextFeature : IHttpContextFeature
    {
        public HttpContext? HttpContext { get; set; }
    }

    private static GlucoseReadTenant Tenant(Guid id) =>
        new(
            new TenantRecord(Id: id, Slug: id.ToString("N")[..8], DisplayName: "T", IsActive: true, IsDemo: false, AllowAccessRequests: true, AllowPublicDocs: false,
                OnboardingCompletedAt: null, SetupHubEnrolledAt: null, SetupStripDismissedRevision: null, PatientRelationship: null, HandedOverAt: null,
                DefaultGlucoseUnits: null, LastReadingAt: null, ShareTokenHash: null, ShareTokenEncrypted: null, ShareTokenSetAt: null,
                ShareLastAccessedAt: null, SysCreatedAt: DateTime.UtcNow, SysUpdatedAt: DateTime.UtcNow, DemoConfig: null),
            new HashSet<string> { Scope.GlucoseRead },
            MembershipLimitTo24Hours: false,
            new HashSet<string> { Scope.GlucoseRead });

    private static (OverviewHub hub,
        Mock<IGroupManager> groups,
        Mock<ITenantOverviewService> overview,
        DefaultHttpContext httpContext) CreateHub()
    {
        var overview = new Mock<ITenantOverviewService>();
        var hub = new OverviewHub(NullLogger<OverviewHub>.Instance, overview.Object);

        var httpContext = new DefaultHttpContext();

        var features = new FeatureCollection();
        features.Set<IHttpContextFeature>(new TestHttpContextFeature { HttpContext = httpContext });

        var callerContext = new Mock<HubCallerContext>();
        callerContext.SetupGet(c => c.ConnectionId).Returns(ConnectionId);
        callerContext.SetupGet(c => c.Features).Returns(features);
        callerContext.SetupGet(c => c.ConnectionAborted).Returns(CancellationToken.None);
        callerContext.SetupGet(c => c.Items).Returns(new Dictionary<object, object?>());

        var groups = new Mock<IGroupManager>();

        hub.Context = callerContext.Object;
        hub.Groups = groups.Object;
        return (hub, groups, overview, httpContext);
    }

    private static void SignIn(DefaultHttpContext httpContext, AuthType authType, string? sessionId = null) =>
        httpContext.Items["AuthContext"] = new AuthContext
        {
            IsAuthenticated = true,
            SubjectId = Subject,
            AuthType = authType,
            SessionId = sessionId,
        };

    private static void ReadsTenants(Mock<ITenantOverviewService> overview, params Guid[] tenants) =>
        overview
            .Setup(o => o.GetGlucoseReadTenantsAsync(Subject, It.IsAny<CancellationToken>()))
            .ReturnsAsync([.. tenants.Select(Tenant)]);

    private static void JoinsNoGroup(Mock<IGroupManager> groups) =>
        groups.Verify(
            g => g.AddToGroupAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()),
            Times.Never);

    [Fact]
    public async Task Authorize_with_session_authcontext_joins_per_tenant_overview_groups()
    {
        var (hub, groups, overview, httpContext) = CreateHub();
        SignIn(httpContext, AuthType.SessionCookie);
        ReadsTenants(overview, TenantA, TenantB);

        var result = await hub.Authorize(new OverviewAuthorizeRequest());

        result.Success.Should().BeTrue();
        result.TenantIds.Should().BeEquivalentTo(new[] { TenantA, TenantB });
        groups.Verify(
            g => g.AddToGroupAsync(ConnectionId, $"{TenantA}:overview", It.IsAny<CancellationToken>()),
            Times.Once);
        groups.Verify(
            g => g.AddToGroupAsync(ConnectionId, $"{TenantB}:overview", It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task Authorize_records_the_tenants_it_admitted_the_connection_to_for_re_checking()
    {
        var (hub, _, overview, httpContext) = CreateHub();
        SignIn(httpContext, AuthType.SessionCookie, sessionId: "laptop");
        ReadsTenants(overview, TenantA, TenantB);

        await hub.Authorize(new OverviewAuthorizeRequest());

        var grant = HubAuthorizationState.Overview(hub.Context);
        grant.Should().NotBeNull();
        grant!.SubjectId.Should().Be(Subject);
        grant.AuthType.Should().Be(AuthType.SessionCookie);
        grant.SessionId.Should().Be("laptop");
        grant.TenantIds.Should().BeEquivalentTo(new[] { TenantA, TenantB });
    }

    /// <summary>Every credential type but a subject's own login, which the overview's HTTP reads refuse too.</summary>
    public static TheoryData<AuthType> CredentialsIssuedForOneTenant()
    {
        var data = new TheoryData<AuthType>();
        foreach (var type in Enum.GetValues<AuthType>().Except([AuthType.SessionCookie, AuthType.LegacyJwt]))
            data.Add(type);
        return data;
    }

    [Theory]
    [MemberData(nameof(CredentialsIssuedForOneTenant))]
    public async Task Authorize_refuses_every_credential_the_http_overview_refuses(AuthType authType)
    {
        var (hub, groups, overview, httpContext) = CreateHub();
        SignIn(httpContext, authType);
        ReadsTenants(overview, TenantA, TenantB);

        var result = await hub.Authorize(new OverviewAuthorizeRequest());

        OverviewCredential.Admits((AuthContext)httpContext.Items["AuthContext"]!).Should().BeFalse();
        result.Success.Should().BeFalse();
        result.Error.Should().Be("The overview hub admits only a sign-in session.");
        overview.VerifyNoOtherCalls();
        JoinsNoGroup(groups);
        HubAuthorizationState.Overview(hub.Context).Should().BeNull();
    }

    [Theory]
    [InlineData(AuthType.SessionCookie)]
    [InlineData(AuthType.LegacyJwt)]
    public async Task Authorize_admits_a_subjects_own_login_on_a_tenant_host(AuthType authType)
    {
        // The guard keys on the credential type, not on a resolved tenant, so a member browsing a
        // tenant subdomain still opens the cross-tenant overview.
        var (hub, groups, overview, httpContext) = CreateHub();
        httpContext.Items["TenantContext"] =
            new TenantContext(TenantA, "tenant-a", "Tenant A", true, false);
        SignIn(httpContext, authType);
        ReadsTenants(overview, TenantA, TenantB);

        var result = await hub.Authorize(new OverviewAuthorizeRequest());

        OverviewCredential.Admits((AuthContext)httpContext.Items["AuthContext"]!).Should().BeTrue();
        result.Success.Should().BeTrue();
        result.TenantIds.Should().BeEquivalentTo(new[] { TenantA, TenantB });
        groups.Verify(
            g => g.AddToGroupAsync(ConnectionId, $"{TenantB}:overview", It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task Authorize_without_a_credential_on_the_connection_is_refused()
    {
        var (hub, groups, overview, _) = CreateHub();

        var result = await hub.Authorize(new OverviewAuthorizeRequest());

        result.Success.Should().BeFalse();
        result.Error.Should().Be("Not authenticated.");
        overview.VerifyNoOtherCalls();
        JoinsNoGroup(groups);
    }

    [Fact]
    public async Task Authorize_with_no_qualifying_tenants_succeeds_with_empty_list_and_no_groups()
    {
        var (hub, groups, overview, httpContext) = CreateHub();
        SignIn(httpContext, AuthType.SessionCookie);
        ReadsTenants(overview);

        var result = await hub.Authorize(new OverviewAuthorizeRequest());

        result.Success.Should().BeTrue();
        result.TenantIds.Should().BeEmpty();
        JoinsNoGroup(groups);
    }

    [Fact]
    public async Task Authorize_with_unauthenticated_authcontext_carrying_subject_is_rejected()
    {
        // The public-share pseudo-context shape: IsAuthenticated = false but a non-null SubjectId.
        var (hub, groups, overview, httpContext) = CreateHub();
        httpContext.Items["AuthContext"] = new AuthContext
        {
            IsAuthenticated = false,
            SubjectId = Subject,
            AuthType = AuthType.None,
        };

        var result = await hub.Authorize(new OverviewAuthorizeRequest());

        result.Success.Should().BeFalse();
        overview.VerifyNoOtherCalls();
        JoinsNoGroup(groups);
    }

    [Fact]
    public async Task Authorize_with_a_login_that_has_no_subject_is_rejected()
    {
        var (hub, groups, overview, httpContext) = CreateHub();
        httpContext.Items["AuthContext"] = new AuthContext
        {
            IsAuthenticated = true,
            SubjectId = null,
            AuthType = AuthType.SessionCookie,
        };

        var result = await hub.Authorize(new OverviewAuthorizeRequest());

        result.Success.Should().BeFalse();
        overview.VerifyNoOtherCalls();
        JoinsNoGroup(groups);
    }

    [Theory]
    [MemberData(nameof(StoreFailureTests.StoreFailures), MemberType = typeof(StoreFailureTests))]
    public async Task Authorize_answers_a_failed_membership_read_with_a_failed_response(Exception failure)
    {
        var (hub, groups, overview, httpContext) = CreateHub();
        SignIn(httpContext, AuthType.SessionCookie);
        overview
            .Setup(o => o.GetGlucoseReadTenantsAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(failure);

        var result = await hub.Authorize(new OverviewAuthorizeRequest());

        result.Success.Should().BeFalse();
        result.Error.Should().Be("Authorization failed.");
        result.TenantIds.Should().BeEmpty();
        JoinsNoGroup(groups);
    }

    [Fact]
    public async Task Authorize_does_not_swallow_a_failure_it_has_no_answer_for()
    {
        var (hub, _, overview, httpContext) = CreateHub();
        SignIn(httpContext, AuthType.SessionCookie);
        overview
            .Setup(o => o.GetGlucoseReadTenantsAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidCastException("defect"));

        var attempt = () => hub.Authorize(new OverviewAuthorizeRequest());

        await attempt.Should().ThrowAsync<InvalidCastException>();
    }
}
