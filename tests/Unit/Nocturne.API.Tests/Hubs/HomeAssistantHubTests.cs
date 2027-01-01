using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Connections.Features;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.API.Extensions;
using Nocturne.API.Hubs;
using Nocturne.API.Middleware;
using Nocturne.API.Services.Alerts;
using Nocturne.API.Services.Alerts.Providers;
using Nocturne.API.Tests.Services.Alerts;
using Nocturne.Core.Contracts.Alerts;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Alerts;
using Nocturne.Core.Models.Authorization;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.API.Tests.Hubs;

/// <summary>
/// A Home Assistant connection subscribes as the OAuth client its token was issued to and receives
/// only that instance's dispatches; an instance counts as connected only while a connection of it
/// lives; and it acknowledges through the same decision as every other client, with the credential
/// and the principal its connection was admitted on.
/// </summary>
[Trait("Category", "Unit")]
public class HomeAssistantHubTests
{
    private static readonly Guid Tenant = Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa");

    private sealed class TestHttpContextFeature : IHttpContextFeature
    {
        public HttpContext? HttpContext { get; set; }
    }

    private readonly IDbContextFactory<NocturneDbContext> _contexts =
        TestDbContextFactory.ForInMemoryDatabase($"ha_hub_{Guid.NewGuid()}", Tenant);

    private readonly HomeAssistantConnections _connections = new();

    private sealed record Connection(
        HomeAssistantHub Hub,
        HubCallerContext Context,
        List<string> JoinedGroups,
        List<object?[]> SentToCaller);

    private Connection Connect(
        string? clientId,
        string[] grantedScopes,
        string connectionId = "conn-1",
        IAlertAcknowledgementService? acknowledgementService = null,
        Guid? subjectId = null,
        ClaimsPrincipal? user = null,
        string? holds = null)
    {
        subjectId ??= Guid.NewGuid();
        var httpContext = new DefaultHttpContext
        {
            RequestServices = new ServiceCollection()
                .AddSingleton(acknowledgementService ?? Mock.Of<IAlertAcknowledgementService>())
                .AddSingleton(_contexts.AsNocturneFactory())
                .BuildServiceProvider(),
        };
        httpContext.SetTenantContext(new TenantContext(Tenant, "default", "Default", IsActive: true, IsDemo: false));
        httpContext.SetAuthContext(new AuthContext
        {
            IsAuthenticated = true,
            AuthType = AuthType.OAuthAccessToken,
            SubjectId = subjectId,
            ClientId = clientId,
        });
        httpContext.SetGrantedScopes(Scope.Normalize(grantedScopes));
        if (holds is not null)
        {
            new RequestMembership(subjectId.Value, Tenant, new MembershipFacts(
                Guid.NewGuid(), new TenantMemberAccess(new HashSet<string> { holds }, false, null), null, null)).StoreOn(httpContext);
        }

        var features = new FeatureCollection();
        features.Set<IHttpContextFeature>(new TestHttpContextFeature { HttpContext = httpContext });

        var callerContext = new Mock<HubCallerContext>();
        callerContext.SetupGet(c => c.ConnectionId).Returns(connectionId);
        callerContext.SetupGet(c => c.Features).Returns(features);
        callerContext.SetupGet(c => c.Items).Returns(new Dictionary<object, object?>());
        callerContext.SetupGet(c => c.ConnectionAborted).Returns(CancellationToken.None);
        callerContext.SetupGet(c => c.User).Returns(user);

        var joined = new List<string>();
        var groups = new Mock<IGroupManager>();
        groups
            .Setup(g => g.AddToGroupAsync(connectionId, It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Callback<string, string, CancellationToken>((_, group, _) => joined.Add(group))
            .Returns(Task.CompletedTask);

        var sent = new List<object?[]>();
        var caller = new Mock<ISingleClientProxy>();
        caller
            .Setup(c => c.SendCoreAsync("alert_dispatch", It.IsAny<object?[]>(), It.IsAny<CancellationToken>()))
            .Callback<string, object?[], CancellationToken>((_, args, _) => sent.Add(args))
            .Returns(Task.CompletedTask);
        var clients = new Mock<IHubCallerClients>();
        clients.SetupGet(c => c.Caller).Returns(caller.Object);

        var hub = new HomeAssistantHub(_connections)
        {
            Context = callerContext.Object,
            Groups = groups.Object,
            Clients = clients.Object,
        };
        return new Connection(hub, callerContext.Object, joined, sent);
    }

    private static string Group(string name) => TenantAwareHub.FormatTenantGroup(Tenant.ToString(), name);

    private async Task<Guid> SeedFailedDeliveryAsync(
        string destination,
        Action<AlertExcursionEntity, AlertInstanceEntity>? shape = null,
        string lastError = HomeAssistantProvider.NotConnected)
    {
        await using var db = await _contexts.CreateDbContextAsync();
        var excursion = new AlertExcursionEntity
        {
            Id = Guid.NewGuid(),
            TenantId = Tenant,
            AlertRuleId = Guid.NewGuid(),
            StartedAt = DateTime.UtcNow.AddMinutes(-20),
        };
        var instance = new AlertInstanceEntity
        {
            Id = Guid.NewGuid(),
            TenantId = Tenant,
            AlertExcursionId = excursion.Id,
            TriggeredAt = excursion.StartedAt,
        };
        var delivery = new AlertDeliveryEntity
        {
            Id = Guid.NewGuid(),
            TenantId = Tenant,
            AlertInstanceId = instance.Id,
            ChannelType = ChannelType.HomeAssistant,
            Destination = destination,
            Payload = JsonSerializer.Serialize(Payload(excursion.Id, instance.Id)),
            Status = "failed",
            LastError = lastError,
            CreatedAt = excursion.StartedAt,
        };
        shape?.Invoke(excursion, instance);
        db.AlertExcursions.Add(excursion);
        db.AlertInstances.Add(instance);
        db.AlertDeliveries.Add(delivery);
        await db.SaveChangesAsync();
        return delivery.Id;
    }

    private static AlertPayload Payload(Guid excursionId, Guid instanceId) => new()
    {
        AlertType = AlertConditionType.Threshold,
        RuleName = "Low",
        Severity = AlertRuleSeverity.Warning,
        TenantId = Tenant,
        GlucoseValue = 62,
        Trend = null,
        TrendRate = null,
        ReadingTimestamp = DateTime.UtcNow,
        SubjectName = "Synthetic",
        ExcursionId = excursionId,
        InstanceId = instanceId,
        ActiveExcursionCount = 1,
    };

    private async Task<string> StatusOfAsync(Guid deliveryId)
    {
        await using var db = await _contexts.CreateDbContextAsync();
        return (await db.AlertDeliveries.IgnoreQueryFilters().SingleAsync(d => d.Id == deliveryId)).Status;
    }

    [Theory]
    [InlineData("kitchen-ha", "garage-ha")]
    [InlineData(null, "garage-ha")]
    [InlineData("kitchen-ha", "")]
    public async Task Subscribe_refuses_any_instance_but_the_client_the_token_was_issued_to(
        string? clientId, string instanceId)
    {
        var connection = Connect(clientId, [Scope.AlertsRead, Scope.GlucoseRead]);

        var subscribe = () => connection.Hub.Subscribe(instanceId);

        await subscribe.Should().ThrowAsync<HubException>();
        connection.JoinedGroups.Should().BeEmpty();
        _connections.IsConnected(Tenant, instanceId).Should().BeFalse();
    }

    [Fact]
    public async Task Subscribe_replays_only_the_connections_own_failed_deliveries()
    {
        var own = await SeedFailedDeliveryAsync("kitchen-ha");
        var other = await SeedFailedDeliveryAsync("garage-ha");
        var connection = Connect("kitchen-ha", [Scope.AlertsReadWrite]);

        await connection.Hub.Subscribe("kitchen-ha");

        connection.SentToCaller.Should().ContainSingle();
        (await StatusOfAsync(own)).Should().Be("delivered");
        (await StatusOfAsync(other)).Should().Be("failed");
        connection.JoinedGroups.Should().Contain(Group("ha:kitchen-ha")).And.NotContain(Group("ha:garage-ha"));
    }

    [Fact]
    public async Task Subscribe_replays_only_the_deliveries_that_failed_because_the_instance_was_not_connected()
    {
        var unreachable = await SeedFailedDeliveryAsync("kitchen-ha");
        var noLongerOwed = await SeedFailedDeliveryAsync("kitchen-ha", lastError: AlertDeliveryService.NoLongerOwed(0));
        var stopped = await SeedFailedDeliveryAsync("kitchen-ha",
            lastError: "Stopped at 2026-12-01T00:00:00.0000000Z: the access of the member who added this channel has ended");
        var connection = Connect("kitchen-ha", [Scope.AlertsReadWrite]);

        await connection.Hub.Subscribe("kitchen-ha");

        connection.SentToCaller.Should().ContainSingle();
        (await StatusOfAsync(unreachable)).Should().Be("delivered");
        (await StatusOfAsync(noLongerOwed)).Should().Be("failed");
        (await StatusOfAsync(stopped)).Should().Be("failed");
    }

    [Fact]
    public async Task Subscribe_does_not_replay_an_alert_a_person_acknowledged()
    {
        var acknowledged = await SeedFailedDeliveryAsync("kitchen-ha", (excursion, _) =>
        {
            excursion.AcknowledgedAt = DateTime.UtcNow.AddMinutes(-1);
            excursion.AcknowledgedBy = "Member";
        });
        var connection = Connect("kitchen-ha", [Scope.AlertsReadWrite]);

        await connection.Hub.Subscribe("kitchen-ha");

        connection.SentToCaller.Should().BeEmpty();
        (await StatusOfAsync(acknowledged)).Should().Be("failed");
    }

    [Fact]
    public async Task Subscribe_replays_a_late_opening_that_was_sent_after_the_alert_was_acknowledged()
    {
        await SeedFailedDeliveryAsync("kitchen-ha", (excursion, _) =>
        {
            excursion.AcknowledgedAt = excursion.StartedAt.AddMinutes(-1);
            excursion.AcknowledgedBy = "Member";
        });
        var connection = Connect("kitchen-ha", [Scope.AlertsReadWrite]);

        await connection.Hub.Subscribe("kitchen-ha");

        connection.SentToCaller.Should().ContainSingle();
    }

    [Fact]
    public async Task Subscribe_replays_an_info_alert_that_was_acknowledged_as_it_was_sent()
    {
        await SeedFailedDeliveryAsync("kitchen-ha", (excursion, _) =>
        {
            excursion.AcknowledgedAt = DateTime.UtcNow.AddMinutes(-1);
            excursion.AcknowledgedBy = ExcursionOpenedHandler.AutoAcknowledgedBy;
        });
        var connection = Connect("kitchen-ha", [Scope.AlertsReadWrite]);

        await connection.Hub.Subscribe("kitchen-ha");

        connection.SentToCaller.Should().ContainSingle();
    }

    /// <summary>Adds a later send of the alert <paramref name="deliveryId"/> belongs to, at an escalation level.</summary>
    private async Task SeedRepeatAsync(Guid deliveryId, int level, string status)
    {
        await using var db = await _contexts.CreateDbContextAsync();
        var opening = await db.AlertDeliveries.IgnoreQueryFilters()
            .Include(d => d.AlertInstance)
            .SingleAsync(d => d.Id == deliveryId);
        db.AlertDeliveries.Add(new AlertDeliveryEntity
        {
            Id = Guid.NewGuid(),
            TenantId = Tenant,
            AlertInstanceId = opening.AlertInstanceId,
            ChannelType = ChannelType.HomeAssistant,
            Destination = opening.Destination,
            Payload = JsonSerializer.Serialize(
                Payload(opening.AlertInstance!.AlertExcursionId, opening.AlertInstanceId) with { Level = level }),
            Status = status,
            LastError = status == "failed" ? HomeAssistantProvider.NotConnected : null,
            CreatedAt = opening.CreatedAt.AddMinutes(5 * level),
        });
        await db.SaveChangesAsync();
    }

    [Fact]
    public async Task Subscribe_replays_an_alert_that_repeated_while_offline_once_with_its_latest_send()
    {
        var opening = await SeedFailedDeliveryAsync("kitchen-ha");
        await SeedRepeatAsync(opening, level: 1, "failed");
        await SeedRepeatAsync(opening, level: 2, "failed");
        var connection = Connect("kitchen-ha", [Scope.AlertsReadWrite]);

        await connection.Hub.Subscribe("kitchen-ha");
        await connection.Hub.Subscribe("kitchen-ha");

        connection.SentToCaller.Should().ContainSingle("a second connection finds the alert announced")
            .Which[0].Should().BeOfType<AlertPayload>().Which.Level.Should().Be(2);
    }

    [Theory]
    [InlineData("pending")]
    [InlineData("expired")]
    public async Task Subscribe_replays_a_failed_send_that_a_later_undelivered_one_followed(string status)
    {
        var opening = await SeedFailedDeliveryAsync("kitchen-ha");
        await SeedRepeatAsync(opening, level: 1, status);
        var connection = Connect("kitchen-ha", [Scope.AlertsReadWrite]);

        await connection.Hub.Subscribe("kitchen-ha");

        connection.SentToCaller.Should().ContainSingle();
        (await StatusOfAsync(opening)).Should().Be("delivered");
    }

    [Fact]
    public async Task Subscribe_does_not_replay_a_failed_send_that_a_later_one_overtook()
    {
        var opening = await SeedFailedDeliveryAsync("kitchen-ha");
        await SeedRepeatAsync(opening, level: 1, "delivered");
        var connection = Connect("kitchen-ha", [Scope.AlertsReadWrite]);

        await connection.Hub.Subscribe("kitchen-ha");

        connection.SentToCaller.Should().BeEmpty();
    }

    /// <summary>Dispatches one alert to the <c>kitchen-ha</c> channel through <paramref name="hub"/>.</summary>
    private async Task SendToKitchenAsync(IHubContext<HomeAssistantHub> hub)
    {
        var excursion = new AlertExcursionEntity
        {
            Id = Guid.NewGuid(),
            TenantId = Tenant,
            AlertRuleId = Guid.NewGuid(),
            StartedAt = DateTime.UtcNow.AddMinutes(-20),
        };
        var instance = new AlertInstanceEntity
        {
            Id = Guid.NewGuid(),
            TenantId = Tenant,
            AlertExcursionId = excursion.Id,
            TriggeredAt = excursion.StartedAt,
        };
        await using (var db = await _contexts.CreateDbContextAsync())
        {
            db.AlertExcursions.Add(excursion);
            db.AlertInstances.Add(instance);
            await db.SaveChangesAsync();
        }
        await using var providers = new ServiceCollection()
            .AddSingleton(new HomeAssistantProvider(hub, _connections, NullLogger<HomeAssistantProvider>.Instance))
            .BuildServiceProvider();
        await DeliveryServices.Build(_contexts.AsNocturneFactory(), SettableTenantAccessor.Resolved(Tenant), providers)
            .DispatchAsync(
                instance.Id,
                [new AlertRuleChannelSnapshot(Guid.NewGuid(), excursion.AlertRuleId, ChannelType.HomeAssistant, "kitchen-ha", null, 0)],
                Payload(excursion.Id, instance.Id),
                CancellationToken.None);
    }

    private async Task<AlertDeliveryEntity> TheDeliveryAsync()
    {
        await using var db = await _contexts.CreateDbContextAsync();
        return await db.AlertDeliveries.IgnoreQueryFilters().SingleAsync();
    }

    [Fact]
    public async Task A_send_that_found_the_instance_not_connected_is_replayed_when_it_subscribes()
    {
        await SendToKitchenAsync(Mock.Of<IHubContext<HomeAssistantHub>>());
        var connection = Connect("kitchen-ha", [Scope.AlertsReadWrite]);

        await connection.Hub.Subscribe("kitchen-ha");

        connection.SentToCaller.Should().ContainSingle();
        (await TheDeliveryAsync()).Status.Should().Be("delivered");
    }

    [Fact]
    public async Task A_send_that_threw_is_replayed_when_the_instance_subscribes()
    {
        var dropped = new Mock<IClientProxy>();
        dropped
            .Setup(p => p.SendCoreAsync(It.IsAny<string>(), It.IsAny<object?[]>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new IOException("The connection dropped mid-send"));
        var hub = new Mock<IHubContext<HomeAssistantHub>>();
        hub.Setup(h => h.Clients.Group(It.IsAny<string>())).Returns(dropped.Object);
        _connections.Add(Tenant, "kitchen-ha", "dropped-connection");
        await SendToKitchenAsync(hub.Object);
        _connections.Remove(Tenant, "kitchen-ha", "dropped-connection");
        var connection = Connect("kitchen-ha", [Scope.AlertsReadWrite]);

        await connection.Hub.Subscribe("kitchen-ha");

        connection.SentToCaller.Should().ContainSingle();
        (await TheDeliveryAsync()).Status.Should().Be("delivered");
    }

    [Fact]
    public async Task Subscribe_replays_a_notice_that_a_rule_cannot_be_evaluated_while_it_stands()
    {
        static void Notice(AlertExcursionEntity excursion, AlertInstanceEntity _)
        {
            excursion.UnevaluableConditionVersion = "v1";
            excursion.EndedAt = AlertExcursionEntity.NoticeStandingEnd;
        }
        var standing = await SeedFailedDeliveryAsync("kitchen-ha", Notice);
        var resolved = await SeedFailedDeliveryAsync("kitchen-ha", (excursion, instance) =>
        {
            Notice(excursion, instance);
            excursion.EndedAt = DateTime.UtcNow.AddMinutes(-1);
            instance.ResolvedAt = excursion.EndedAt;
        });
        var connection = Connect("kitchen-ha", [Scope.AlertsReadWrite]);

        await connection.Hub.Subscribe("kitchen-ha");

        connection.SentToCaller.Should().ContainSingle();
        (await StatusOfAsync(standing)).Should().Be("delivered");
        (await StatusOfAsync(resolved)).Should().Be("failed");
    }

    [Fact]
    public async Task A_token_that_only_reads_alerts_stands_for_the_instance_when_its_holder_writes_them()
    {
        await SeedFailedDeliveryAsync("kitchen-ha");
        var connection = Connect("kitchen-ha", [Scope.AlertsRead], holds: Scope.FullAccess);

        await connection.Hub.Subscribe("kitchen-ha");

        connection.SentToCaller.Should().ContainSingle();
        _connections.IsConnected(Tenant, "kitchen-ha").Should().BeTrue();
    }

    [Fact]
    public async Task A_member_who_only_reads_alerts_listens_live_and_settles_no_delivery()
    {
        await SeedFailedDeliveryAsync("kitchen-ha");
        var connection = Connect("kitchen-ha", [Scope.AlertsRead], holds: Scope.AlertsRead);

        await connection.Hub.Subscribe("kitchen-ha");

        connection.JoinedGroups.Should().Contain([Group("ha:kitchen-ha"), Group("ha-alerts")]);
        connection.SentToCaller.Should().BeEmpty();
        _connections.IsConnected(Tenant, "kitchen-ha").Should().BeFalse();
        await using var db = await _contexts.CreateDbContextAsync();
        (await db.AlertDeliveries.SingleAsync()).Status.Should().Be("failed");
    }

    [Fact]
    public async Task An_instance_is_connected_only_while_one_of_its_connections_lives()
    {
        var first = Connect("kitchen-ha", [Scope.AlertsReadWrite], connectionId: "conn-1");
        var second = Connect("kitchen-ha", [Scope.AlertsReadWrite], connectionId: "conn-2");

        await first.Hub.Subscribe("kitchen-ha");
        await first.Hub.Subscribe("kitchen-ha");
        await second.Hub.Subscribe("kitchen-ha");

        await first.Hub.OnDisconnectedAsync(null);
        _connections.IsConnected(Tenant, "kitchen-ha").Should().BeTrue();

        await second.Hub.OnDisconnectedAsync(null);
        _connections.IsConnected(Tenant, "kitchen-ha").Should().BeFalse();
    }

    [Theory]
    [InlineData(false, new[] { Scope.AlertsRead })]
    [InlineData(true, new[] { Scope.AlertsRead, Scope.GlucoseRead })]
    public async Task The_glucose_relay_is_joined_only_by_a_credential_that_reads_glucose(
        bool joinsRelay, string[] scopes)
    {
        var connection = Connect("kitchen-ha", scopes);

        await connection.Hub.Subscribe("kitchen-ha");

        connection.JoinedGroups.Contains(Group("ha-glucose")).Should().Be(joinsRelay);
        connection.JoinedGroups.Should().Contain(Group("ha-alerts"));
    }

    private static Mock<IAlertAcknowledgementService> Decides(
        Guid excursionId, string acknowledgedBy, AlertAcknowledgementOutcome outcome)
    {
        var service = new Mock<IAlertAcknowledgementService>();
        service
            .Setup(s => s.AcknowledgeExcursionAsync(
                Tenant, excursionId, acknowledgedBy, It.IsAny<AlertAcknowledgementAuthority>(), true,
                It.IsAny<CancellationToken>(), It.IsAny<AcknowledgementOrigin?>()))
            .ReturnsAsync(outcome);
        return service;
    }

    [Theory]
    [InlineData(AlertAcknowledgementOutcome.Muted, Scope.DeviceNotify)]
    [InlineData(AlertAcknowledgementOutcome.Acknowledged, Scope.AlertsReadWrite)]
    public async Task Acknowledge_hands_the_connections_own_authority_to_the_decision_and_returns_its_outcome(
        AlertAcknowledgementOutcome decided, string grantedScope)
    {
        var excursionId = Guid.NewGuid();
        var subjectId = Guid.NewGuid();
        var service = Decides(excursionId, "Kitchen", decided);
        var connection = Connect(
            "kitchen-ha", [grantedScope], acknowledgementService: service.Object, subjectId: subjectId);

        var outcome = await connection.Hub.Acknowledge(excursionId, "Kitchen");

        outcome.Should().Be(decided);
        service.Verify(
            s => s.AcknowledgeExcursionAsync(
                Tenant,
                excursionId,
                "Kitchen",
                It.Is<AlertAcknowledgementAuthority>(a =>
                    a.SubjectId == subjectId && a.GrantedScopes.SetEquals(new[] { grantedScope })),
                true,
                It.IsAny<CancellationToken>(), new AcknowledgementOrigin("home_assistant", null)),
            Times.Once);
    }

    [Fact]
    public async Task Acknowledge_judges_the_authorization_the_connection_was_admitted_on_not_the_raw_request()
    {
        var excursionId = Guid.NewGuid();
        var (admittedSubject, grant) = (Guid.NewGuid(), Guid.NewGuid());
        var service = Decides(excursionId, "Kitchen", AlertAcknowledgementOutcome.Muted);
        var connection = Connect("kitchen-ha", [Scope.AlertsReadWrite], acknowledgementService: service.Object);
        HubAuthorizationState.Grant(connection.Context, new HubAuthorization(
            Tenant, new HashSet<string> { Scope.DeviceNotify }, HubCredentialKind.Subject, admittedSubject,
            HistoryClamped: false)
        { Source = new HubCredentialSource(AuthType.OAuthAccessToken, admittedSubject, grant, new HashSet<string>(), LimitTo24Hours: false, ExpiresAt: null) });

        await connection.Hub.Acknowledge(excursionId, "Kitchen");

        service.Verify(
            s => s.AcknowledgeExcursionAsync(
                Tenant,
                excursionId,
                "Kitchen",
                It.Is<AlertAcknowledgementAuthority>(a =>
                    a.SubjectId == admittedSubject && a.GrantId == grant && a.GrantedScopes.SetEquals(new[] { Scope.DeviceNotify })),
                true,
                It.IsAny<CancellationToken>(), It.IsAny<AcknowledgementOrigin?>()),
            Times.Once);
    }

    [Fact]
    public async Task Acknowledge_records_the_authenticated_principal_over_the_name_the_caller_supplies()
    {
        var excursionId = Guid.NewGuid();
        var service = Decides(excursionId, "Alice", AlertAcknowledgementOutcome.Acknowledged);
        var user = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, "Alice")], "Nocturne"));
        var connection = Connect(
            "kitchen-ha", [Scope.AlertsReadWrite], acknowledgementService: service.Object, user: user);

        var outcome = await connection.Hub.Acknowledge(excursionId, "Bob");

        outcome.Should().Be(AlertAcknowledgementOutcome.Acknowledged);
    }
}
