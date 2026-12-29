using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Connections.Features;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.API.Hubs;
using Nocturne.API.Services.Identity;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models.Authorization;
using Xunit;
using Nocturne.API.Tests.Infrastructure;

namespace Nocturne.API.Tests.Hubs;

/// <summary>
/// Covers the in-band Authorize wiring on <see cref="DataHub"/>: a token is routed through
/// <see cref="IHubTokenAuthorizer"/> against the connection's immutable tenant, only an authorized
/// token joins the tenant-scoped "authorized" group, and Subscribe joins a category group only when
/// the connection's credential holds the scope governing it.
/// </summary>
[Trait("Category", "Unit")]
public class DataHubAuthorizeTests
{
    private static readonly Guid Tenant = Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa");
    private static readonly Guid Subject = Guid.Parse("bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb");
    private const string ConnectionId = "conn-1";

    private sealed class TestHttpContextFeature : IHttpContextFeature
    {
        public HttpContext? HttpContext { get; set; }
    }

    private readonly ClientDeviceConnections _deviceConnections = new();

    private (DataHub hub, Mock<IGroupManager> groups, Mock<IHubTokenAuthorizer> authorizer) CreateHub(
        bool connectionEnded = false)
    {
        var authorizer = new Mock<IHubTokenAuthorizer>();
        var hub = new DataHub(NullLogger<DataHub>.Instance, authorizer.Object, _deviceConnections);

        var httpContext = new DefaultHttpContext();
        httpContext.Items["TenantContext"] =
            new TenantContext(Tenant, "default", "Default", IsActive: true, IsDemo: false);

        var features = new FeatureCollection();
        features.Set<IHttpContextFeature>(new TestHttpContextFeature { HttpContext = httpContext });

        var callerContext = new Mock<HubCallerContext>();
        callerContext.SetupGet(c => c.ConnectionId).Returns(ConnectionId);
        callerContext.SetupGet(c => c.Features).Returns(features);
        callerContext.SetupGet(c => c.ConnectionAborted).Returns(new CancellationToken(connectionEnded));
        callerContext.SetupGet(c => c.Items).Returns(new Dictionary<object, object?>());

        var groups = new Mock<IGroupManager>();

        hub.Context = callerContext.Object;
        hub.Groups = groups.Object;
        return (hub, groups, authorizer);
    }

    private static HubAuthorization Authorized(params string[] scopes) =>
        new(Tenant, Scope.Normalize(scopes), HubCredentialKind.Subject, Subject, HistoryClamped: false);

    [Fact]
    public async Task Authorize_with_token_accepted_by_authorizer_joins_tenant_authorized_group()
    {
        var (hub, groups, authorizer) = CreateHub();
        authorizer
            .Setup(a => a.AuthorizeTokenAsync("oauth-jwt", Tenant, Scope.GlucoseRead))
            .ReturnsAsync(Authorized(Scope.GlucoseRead));

        var result = await hub.Authorize(new AuthorizeRequest { Token = "oauth-jwt" });

        groups.Verify(
            g => g.AddToGroupAsync(ConnectionId, $"{Tenant}:authorized", It.IsAny<CancellationToken>()),
            Times.Once);
        System.Text.Json.JsonSerializer.Serialize(result).Should().Contain("\"success\":true");
    }

    [Theory]
    [InlineData(HubCredentialKind.Subject, "authorized,user-bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb,user-bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb-general,user-bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb-alerts,user-bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb-glucose")]
    [InlineData(HubCredentialKind.Infrastructure, "authorized,relay")]
    [InlineData(HubCredentialKind.Restricted, "")]
    public async Task Authorize_joins_the_tenant_wide_groups_of_the_credentials_kind_alone(
        HubCredentialKind kind, string groupNames)
    {
        var (hub, groups, authorizer) = CreateHub();
        authorizer
            .Setup(a => a.AuthorizeTokenAsync("token", Tenant, Scope.GlucoseRead))
            .ReturnsAsync(Authorized(Scope.GlucoseRead) with { Kind = kind });

        var result = await hub.Authorize(new AuthorizeRequest { Token = "token" });

        System.Text.Json.JsonSerializer.Serialize(result).Should().Contain("\"success\":true");
        groups.Invocations.Select(i => (string)i.Arguments[1]!).Should().BeEquivalentTo(
            groupNames.Split(',', StringSplitOptions.RemoveEmptyEntries).Select(name => $"{Tenant}:{name}"));
    }

    [Theory]
    [InlineData(HubCredentialKind.Subject, true)]
    [InlineData(HubCredentialKind.Restricted, false)]
    public async Task A_grants_connection_counts_as_live_from_joining_the_device_alerts_until_it_closes(
        HubCredentialKind kind, bool live)
    {
        var grant = Guid.NewGuid();
        var (hub, _, authorizer) = CreateHub();
        authorizer
            .Setup(a => a.AuthorizeTokenAsync("token", Tenant, Scope.GlucoseRead))
            .ReturnsAsync(Authorized(Scope.GlucoseRead) with
            {
                Kind = kind,
                Source = new HubCredentialSource(
                    AuthType.OAuthAccessToken, Subject, grant, new HashSet<string>(), LimitTo24Hours: false, ExpiresAt: null),
            });
        _deviceConnections.IsConnected(Tenant, grant).Should().BeFalse();

        await hub.Authorize(new AuthorizeRequest { Token = "token" });
        _deviceConnections.IsConnected(Tenant, grant).Should().Be(live);

        await hub.OnDisconnectedAsync(null);
        _deviceConnections.IsConnected(Tenant, grant).Should().BeFalse();
    }

    /// <summary>OnDisconnectedAsync can run before Authorize finishes, and then finds nothing to remove.</summary>
    [Fact]
    public async Task A_connection_that_ended_while_it_authorized_does_not_stay_live()
    {
        var grant = Guid.NewGuid();
        var (hub, _, authorizer) = CreateHub(connectionEnded: true);
        authorizer
            .Setup(a => a.AuthorizeTokenAsync("token", Tenant, Scope.GlucoseRead))
            .ReturnsAsync(Authorized(Scope.GlucoseRead) with
            {
                Source = new HubCredentialSource(
                    AuthType.OAuthAccessToken, Subject, grant, new HashSet<string>(), LimitTo24Hours: false, ExpiresAt: null),
            });

        await hub.Authorize(new AuthorizeRequest { Token = "token" });

        _deviceConnections.IsConnected(Tenant, grant).Should().BeFalse();
    }

    [Fact]
    public async Task Authorize_refuses_a_handshake_credential_that_may_not_read_glucose()
    {
        var (hub, groups, _) = CreateHub();
        HubAuthorizationState.Grant(hub.Context, Authorized(Scope.TreatmentsRead));

        var result = await hub.Authorize(new AuthorizeRequest());

        System.Text.Json.JsonSerializer.Serialize(result).Should().Contain("\"success\":false");
        groups.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task Authorize_with_rejected_token_does_not_join_group()
    {
        var (hub, groups, authorizer) = CreateHub();
        authorizer
            .Setup(a => a.AuthorizeTokenAsync(
                It.IsAny<string>(), It.IsAny<Guid?>(), It.IsAny<string>()))
            .ReturnsAsync((HubAuthorization?)null);

        var result = await hub.Authorize(new AuthorizeRequest { Token = "bad-token" });

        groups.Verify(
            g => g.AddToGroupAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()),
            Times.Never);
        System.Text.Json.JsonSerializer.Serialize(result).Should().Contain("\"success\":false");
    }

    [Fact]
    public async Task Authorize_passes_the_connections_tenant_to_the_authorizer()
    {
        var (hub, _, authorizer) = CreateHub();
        authorizer
            .Setup(a => a.AuthorizeTokenAsync(It.IsAny<string>(), It.IsAny<Guid?>(), It.IsAny<string>()))
            .ReturnsAsync((HubAuthorization?)null);

        await hub.Authorize(new AuthorizeRequest { Token = "tok" });

        // The tenant handed to the authorizer is the connection's resolved tenant — a token
        // from another tenant can never be checked against anything else.
        authorizer.Verify(
            a => a.AuthorizeTokenAsync("tok", Tenant, Scope.GlucoseRead),
            Times.Once);
    }

    [Fact]
    public async Task Authorize_reports_write_only_when_the_credential_can_write()
    {
        var (hub, _, authorizer) = CreateHub();
        authorizer
            .Setup(a => a.AuthorizeTokenAsync(It.IsAny<string>(), It.IsAny<Guid?>(), It.IsAny<string>()))
            .ReturnsAsync(Authorized(Scope.GlucoseRead));

        var result = await hub.Authorize(new AuthorizeRequest { Token = "tok" });

        var json = System.Text.Json.JsonSerializer.Serialize(result);
        json.Should().Contain("\"read\":true");
        json.Should().Contain("\"write\":false");
    }

    [Fact]
    public async Task Subscribe_joins_only_the_categories_the_credential_is_scoped_for()
    {
        var (hub, groups, authorizer) = CreateHub();
        authorizer
            .Setup(a => a.AuthorizeTokenAsync(It.IsAny<string>(), It.IsAny<Guid?>(), It.IsAny<string>()))
            .ReturnsAsync(Authorized(Scope.GlucoseRead));
        await hub.Authorize(new AuthorizeRequest { Token = "tok" });

        var result = await hub.Subscribe(new StorageSubscribeRequest
        {
            Collections = ["entries", "glucose", "treatments", "care", "devicestatus"],
        });

        groups.Verify(
            g => g.AddToGroupAsync(ConnectionId, $"{Tenant}:entries", It.IsAny<CancellationToken>()),
            Times.Once);
        groups.Verify(
            g => g.AddToGroupAsync(ConnectionId, $"{Tenant}:glucose", It.IsAny<CancellationToken>()),
            Times.Once);
        foreach (var denied in new[] { "treatments", "care", "devicestatus" })
        {
            groups.Verify(
                g => g.AddToGroupAsync(ConnectionId, $"{Tenant}:{denied}", It.IsAny<CancellationToken>()),
                Times.Never);
        }

        System.Text.Json.JsonSerializer.Serialize(result)
            .Should().Contain("[\"entries\",\"glucose\"]");
    }

    [Fact]
    public async Task Subscribe_never_joins_an_unclassified_collection()
    {
        var (hub, groups, authorizer) = CreateHub();
        authorizer
            .Setup(a => a.AuthorizeTokenAsync(It.IsAny<string>(), It.IsAny<Guid?>(), It.IsAny<string>()))
            .ReturnsAsync(Authorized(Scope.FullAccess));
        await hub.Authorize(new AuthorizeRequest { Token = "tok" });

        await hub.Subscribe(new StorageSubscribeRequest { Collections = ["subjects"] });

        groups.Verify(
            g => g.AddToGroupAsync(It.IsAny<string>(), $"{Tenant}:subjects", It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Theory]
    [InlineData(Scope.FoodRead, true)]
    [InlineData(Scope.TreatmentsRead, false)]
    public async Task Subscribe_joins_food_only_with_the_food_read_scope(string scope, bool joins)
    {
        var (hub, groups, authorizer) = CreateHub();
        authorizer
            .Setup(a => a.AuthorizeTokenAsync(It.IsAny<string>(), It.IsAny<Guid?>(), It.IsAny<string>()))
            .ReturnsAsync(Authorized(Scope.GlucoseRead, scope));
        await hub.Authorize(new AuthorizeRequest { Token = "tok" });

        await hub.Subscribe(new StorageSubscribeRequest { Collections = ["food"] });

        groups.Verify(
            g => g.AddToGroupAsync(ConnectionId, $"{Tenant}:food", It.IsAny<CancellationToken>()),
            joins ? Times.Once() : Times.Never());
    }

    [Theory]
    [MemberData(nameof(StoreFailureTests.StoreFailures), MemberType = typeof(StoreFailureTests))]
    public async Task Authorize_answers_a_failed_credential_check_as_unsuccessful(Exception failure)
    {
        var (hub, groups, authorizer) = CreateHub();
        authorizer
            .Setup(a => a.AuthorizeTokenAsync("oauth-jwt", Tenant, Scope.GlucoseRead))
            .ThrowsAsync(failure);

        var result = await hub.Authorize(new AuthorizeRequest { Token = "oauth-jwt" });

        System.Text.Json.JsonSerializer.Serialize(result).Should().Contain("\"success\":false");
        groups.Verify(
            g => g.AddToGroupAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task Authorize_does_not_swallow_a_failure_it_has_no_answer_for()
    {
        var (hub, _, authorizer) = CreateHub();
        authorizer
            .Setup(a => a.AuthorizeTokenAsync("oauth-jwt", Tenant, Scope.GlucoseRead))
            .ThrowsAsync(new InvalidCastException("defect"));

        var attempt = () => hub.Authorize(new AuthorizeRequest { Token = "oauth-jwt" });

        await attempt.Should().ThrowAsync<InvalidCastException>();
    }
}
