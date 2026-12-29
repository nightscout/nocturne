using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.API.Authorization;
using Nocturne.API.Attributes;
using Nocturne.API.Controllers.V4.Monitoring;
using Nocturne.API.Controllers.V4.Platform;
using Nocturne.API.Services.Platform;
using Nocturne.API.Services.Relay;
using Nocturne.API.Tests.Infrastructure;
using Nocturne.API.Tests.Services.Relay;
using Nocturne.Core.Contracts.Alerts;
using Nocturne.Core.Models.Alerts;
using Nocturne.Core.Models.Authorization;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;

namespace Nocturne.API.Tests.Controllers.V4;

[Trait("Category", "Unit")]
public class AlertDeliveryEndpointTests
{
    private readonly Mock<INocturneDbContextFactory> _contextFactoryMock = new();
    private readonly Mock<IAlertAcknowledgementService> _acknowledgementServiceMock = new();
    private readonly Mock<IAlertDeliveryService> _deliveryServiceMock = new();
    private readonly SettableTenantAccessor _tenantAccessor = new();
    private readonly Mock<ILogger<AlertsController>> _loggerMock = new();
    private readonly Mock<IRelayDiscordNotice> _relayDiscord = new();
    private readonly Mock<IRelayNoticeOutbox> _relayNotices = new();

    private AlertsController CreateController()
    {
        var controller = new AlertsController(
            _contextFactoryMock.Object,
            _acknowledgementServiceMock.Object,
            _deliveryServiceMock.Object,
            Mock.Of<IAlertSnoozeService>(),
            _tenantAccessor,
            _loggerMock.Object, time: TimeProvider.System);

        controller.ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext()
        };

        return controller;
    }

    [Fact]
    public async Task MarkDelivered_CallsService_WithCorrectParams()
    {
        // Arrange
        var deliveryId = Guid.NewGuid();
        var request = new MarkDeliveredRequest
        {
            PlatformMessageId = "msg-123",
            PlatformThreadId = "thread-456",
        };
        var controller = CreateController();

        // Act
        var result = await controller.MarkDelivered(deliveryId, request, _relayDiscord.Object, _relayNotices.Object, CancellationToken.None);

        // Assert
        result.Should().BeOfType<NoContentResult>();
        _deliveryServiceMock.Verify(
            s => s.MarkDeliveredAsync(deliveryId, "msg-123", "thread-456", It.IsAny<CancellationToken>()),
            Times.Once);
        _relayDiscord.Verify(n => n.ClearAsync(deliveryId, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task MarkFailed_CallsService_WithCorrectParams()
    {
        // Arrange
        var deliveryId = Guid.NewGuid();
        var request = new MarkFailedRequest { Error = "timeout", Failure = ChatSendFailure.NotSent };
        var controller = CreateController();

        // Act
        var result = await controller.MarkFailed(deliveryId, request, _relayDiscord.Object, _relayNotices.Object, CancellationToken.None);

        // Assert
        result.Should().BeOfType<NoContentResult>();
        _deliveryServiceMock.Verify(
            s => s.MarkFailedAsync(deliveryId, "timeout", ChatSendFailure.NotSent, It.IsAny<CancellationToken>()),
            Times.Once);
        _relayDiscord.Verify(n => n.RaiseAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task MarkFailed_that_the_relay_could_not_send_is_counted_against_the_relay()
    {
        var deliveryId = Guid.NewGuid();
        var request = new MarkFailedRequest { Error = "relay down", RelayFault = true };

        var controller = CreateController();
        controller.HttpContext.Items["AuthContext"] = new AuthContext { IsAuthenticated = true, AuthType = AuthType.InstanceKey };

        await controller.MarkFailed(deliveryId, request, _relayDiscord.Object, _relayNotices.Object, CancellationToken.None);

        _deliveryServiceMock.Verify(s => s.MarkRelayFailedAsync(deliveryId, "relay down", ChatSendFailure.Unknown, It.IsAny<CancellationToken>()), Times.Once);
        _deliveryServiceMock.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task MarkFailed_for_an_account_the_relay_holds_no_link_for_tells_its_member()
    {
        var deliveryId = Guid.NewGuid();
        var request = new MarkFailedRequest { Error = "not linked", RelayError = RelayProtocol.ChatErrors.NotLinked, Failure = ChatSendFailure.Refused };

        var result = await CreateController().MarkFailed(deliveryId, request, _relayDiscord.Object, _relayNotices.Object, CancellationToken.None);

        result.Should().BeOfType<NoContentResult>();
        _deliveryServiceMock.Verify(s => s.MarkFailedAsync(deliveryId, "not linked", ChatSendFailure.Refused, It.IsAny<CancellationToken>()), Times.Once);
        _relayDiscord.Verify(n => n.RaiseAsync(deliveryId, It.IsAny<CancellationToken>()), Times.Once);
    }

    /// <summary>
    /// The relay is one for every tenant and pauses for all of them, so only the instance's own bot counts for
    /// or against it. The report of any other credential still settles its own delivery.
    /// </summary>
    [Theory]
    [InlineData(AuthType.InstanceKey, true)]
    [InlineData(AuthType.ApiKey, false)]
    [InlineData(AuthType.DirectGrant, false)]
    [InlineData(AuthType.SessionCookie, false)]
    [InlineData(AuthType.PlatformAccess, false)]
    public async Task Only_the_instances_own_bot_counts_for_the_relay(AuthType caller, bool counts)
    {
        var deliveryId = Guid.NewGuid();
        var controller = CreateController();
        controller.HttpContext.Items["AuthContext"] = new AuthContext { IsAuthenticated = true, AuthType = caller };

        await controller.MarkFailed(
            deliveryId, new MarkFailedRequest { Error = "down", RelayFault = true }, _relayDiscord.Object, _relayNotices.Object, CancellationToken.None);
        await controller.MarkDelivered(
            deliveryId, new MarkDeliveredRequest { PlatformMessageId = "m" }, _relayDiscord.Object, _relayNotices.Object, CancellationToken.None);

        var (forTheRelay, forTheDelivery) = counts ? (Times.Once(), Times.Never()) : (Times.Never(), Times.Once());
        _deliveryServiceMock.Verify(s => s.MarkRelayFailedAsync(deliveryId, "down", ChatSendFailure.Unknown, It.IsAny<CancellationToken>()), forTheRelay);
        _deliveryServiceMock.Verify(s => s.MarkFailedAsync(deliveryId, "down", ChatSendFailure.Unknown, It.IsAny<CancellationToken>()), forTheDelivery);
        _deliveryServiceMock.Verify(s => s.MarkRelayDeliveredAsync(deliveryId, "m", null, It.IsAny<CancellationToken>()), forTheRelay);
        _deliveryServiceMock.Verify(s => s.MarkDeliveredAsync(deliveryId, "m", null, It.IsAny<CancellationToken>()), forTheDelivery);
        _relayNotices.Verify(n => n.MarkFailedAsync(deliveryId, "down", ChatSendFailure.Unknown, It.IsAny<CancellationToken>()), forTheRelay);
        _relayNotices.Verify(n => n.MarkDeliveredAsync(deliveryId, It.IsAny<CancellationToken>()), forTheRelay);
    }

    [Fact]
    public async Task MarkFailed_with_a_platform_message_records_that_message_failed()
    {
        var deliveryId = Guid.NewGuid();
        var request = new MarkFailedRequest { Error = "window closed", PlatformMessageId = "wamid.1", Failure = ChatSendFailure.Refused };
        var controller = CreateController();

        var result = await controller.MarkFailed(deliveryId, request, _relayDiscord.Object, _relayNotices.Object, CancellationToken.None);

        result.Should().BeOfType<NoContentResult>();
        _deliveryServiceMock.Verify(
            s => s.MarkSentMessageFailedAsync(deliveryId, "wamid.1", "window closed", ChatSendFailure.Refused, It.IsAny<CancellationToken>()),
            Times.Once);
        _deliveryServiceMock.Verify(
            s => s.MarkFailedAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<ChatSendFailure>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task A_report_of_a_relay_notice_goes_to_the_notice_and_to_no_alert()
    {
        var notice = Guid.NewGuid();
        _relayNotices.Setup(n => n.MarkDeliveredAsync(notice, It.IsAny<CancellationToken>())).ReturnsAsync(true);
        _relayNotices.Setup(n => n.MarkFailedAsync(notice, "refused", ChatSendFailure.Refused, It.IsAny<CancellationToken>())).ReturnsAsync(true);

        var controller = CreateController();
        controller.HttpContext.Items["AuthContext"] = new AuthContext { IsAuthenticated = true, AuthType = AuthType.InstanceKey };

        await controller.MarkDelivered(
            notice, new MarkDeliveredRequest(), _relayDiscord.Object, _relayNotices.Object, CancellationToken.None);
        await controller.MarkFailed(
            notice, new MarkFailedRequest { Error = "refused", Failure = ChatSendFailure.Refused },
            _relayDiscord.Object, _relayNotices.Object, CancellationToken.None);

        _relayNotices.VerifyAll();
        _deliveryServiceMock.VerifyNoOtherCalls();
        _relayDiscord.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task GetDeliveryPayload_ReadsBackThePayloadTheDeliveryWasDispatchedWith()
    {
        var tenant = Guid.CreateVersion7();
        var ctx = new NocturneDbContext(new DbContextOptionsBuilder<NocturneDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options)
        { TenantId = tenant };
        var payload = new Nocturne.Core.Models.AlertPayload
        {
            Kind = Nocturne.Core.Models.Alerts.AlertPayloadKind.Excursion,
            AlertType = Nocturne.Core.Models.Alerts.AlertConditionType.Threshold,
            RuleName = "Urgent low",
            Severity = Nocturne.Core.Models.Alerts.AlertRuleSeverity.Critical,
            SubjectName = "Alex",
            GlucoseValue = 54,
            Trend = "SingleDown",
            TrendRate = -2.0m,
            ReadingTimestamp = new DateTime(2026, 11, 26, 3, 0, 0, DateTimeKind.Utc),
            ExcursionId = Guid.CreateVersion7(),
            InstanceId = Guid.CreateVersion7(),
            TenantId = tenant,
            ActiveExcursionCount = 1,
        };
        var delivery = new Nocturne.Infrastructure.Data.Entities.AlertDeliveryEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenant,
            AlertInstanceId = Guid.CreateVersion7(),
            ChannelType = Nocturne.Core.Models.Alerts.ChannelType.WhatsAppDm,
            Destination = "61400000000",
            Payload = System.Text.Json.JsonSerializer.Serialize(payload),
            Status = "delivered",
        };
        ctx.AlertDeliveries.Add(delivery);
        await ctx.SaveChangesAsync();

        var found = await new AlertsController(
            new TestNocturneDbContextFactory(ctx),
            _acknowledgementServiceMock.Object,
            _deliveryServiceMock.Object,
            Mock.Of<IAlertSnoozeService>(),
            _tenantAccessor,
            _loggerMock.Object, time: TimeProvider.System).GetDeliveryPayload(delivery.Id, CancellationToken.None);
        var missing = await new AlertsController(
            new TestNocturneDbContextFactory(ctx),
            _acknowledgementServiceMock.Object,
            _deliveryServiceMock.Object,
            Mock.Of<IAlertSnoozeService>(),
            _tenantAccessor,
            _loggerMock.Object, time: TimeProvider.System).GetDeliveryPayload(Guid.CreateVersion7(), CancellationToken.None);

        found.Result.Should().BeOfType<OkObjectResult>().Which.Value.Should().BeEquivalentTo(payload);
        missing.Result.Should().BeOfType<NotFoundResult>();
    }

    [Fact]
    public void GetDeliveryPayload_RequiresAlertsReadWrite()
    {
        typeof(AlertsController).GetMethod(nameof(AlertsController.GetDeliveryPayload))!
            .GetCustomAttributes(typeof(RequireScopeAttribute), inherit: true)
            .Cast<RequireScopeAttribute>()
            .Should().ContainSingle().Which.RequiredScopes.Should().Equal(Scope.AlertsReadWrite);
    }

    [Fact]
    public void GetDeliveryPayload_RefusesAnAlertsReadOnlyCaller()
    {
        Authorize(new HashSet<string> { Scope.AlertsRead }).Should().BeOfType<ScopeForbiddenResult>();
    }

    [Fact]
    public void GetDeliveryPayload_RefusesAGuestLinkCaller()
    {
        var guestScopes = Scope.Normalize(
            Scope.ValidateGrantScopes(Scope.AllowedGuestScopes, OAuthGrantTypes.Guest));

        guestScopes.Should().Contain(Scope.AlertsRead);
        Authorize(guestScopes).Should().BeOfType<ScopeForbiddenResult>();
    }

    [Theory]
    [InlineData(Scope.AlertsReadWrite)]
    [InlineData(Scope.FullAccess)]
    public void GetDeliveryPayload_AdmitsAnAlertsReadWriteCaller(string scope)
    {
        Authorize(new HashSet<string> { scope }).Should().BeNull();
    }

    private static IActionResult? Authorize(IReadOnlySet<string> grantedScopes) =>
        ActionGate.Evaluate(
            typeof(AlertsController),
            nameof(AlertsController.GetDeliveryPayload),
            grantedScopes,
            new AuthContext { IsAuthenticated = true });

    [Fact]
    public async Task Heartbeat_Returns200()
    {
        // Arrange
        await using var rig = new RelayRig();
        var health = new RelayHealthService(rig.Store, rig.Entitlements, rig.Time, NullLogger<RelayHealthService>.Instance);
        var controller = new SystemController(
            new BotHealthService(TimeProvider.System), TestRelayGate.Off, rig.Store, health, NullLogger<SystemController>.Instance);
        controller.ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext()
        };

        var request = new HeartbeatRequest
        {
            Service = "discord-bot",
            Platforms = ["discord"]
        };

        // Act
        var result = await controller.Heartbeat(request, CancellationToken.None);

        // Assert
        result.Should().BeOfType<OkResult>();
    }
}
