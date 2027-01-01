using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Connections.Features;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.API.Extensions;
using Nocturne.API.Hubs;
using Nocturne.API.Services.Alerts;
using Nocturne.API.Services.Notifications;
using Nocturne.API.Services.Realtime;
using Nocturne.API.Services.Identity;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Alerts;
using Nocturne.Core.Models.Authorization;
using Nocturne.API.Tests.Infrastructure;

namespace Nocturne.API.Tests.Hubs;

/// <summary>
/// A subscriber to the alarm hub hears the alarm still sounding once it has joined the room, and a
/// failed replay never fails the subscribe. An ack goes through <see cref="IAlarmAckHandler"/>.
/// </summary>
[Trait("Category", "Unit")]
public class AlarmHubTests
{
    private static readonly Guid Tenant = Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa");
    private const string InstanceKeyHash = "instance-key-hash";

    private static readonly EngineAlarm Sounding = new(HubEvent.EngineUrgentAlarm, new NotificationBase
    {
        Level = 2,
        Title = "Urgent low",
        Group = "0192a3b4-0000-7000-8000-000000000001",
    });

    private sealed class TestHttpContextFeature : IHttpContextFeature
    {
        public HttpContext? HttpContext { get; set; }
    }

    private readonly Mock<IEngineAlarmRelay> _relay = new();
    private readonly OverlayAlarmState _overlayAlarms = new();
    private readonly Mock<IAlarmAckHandler> _ackHandler = new();
    private readonly Mock<IHubTokenAuthorizer> _tokenAuthorizer = new();
    private readonly List<string> _calls = [];
    private readonly List<(string Method, object?[] Args)> _sentToCaller = [];

    private static HubAuthorization Authorization(HubCredentialKind kind) => new(
        Tenant,
        Scope.Normalize([Scope.FullAccess]),
        kind,
        kind == HubCredentialKind.Subject ? Guid.NewGuid() : null,
        HistoryClamped: false);

    private static string AlarmRoom => TenantAwareHub.FormatTenantGroup(Tenant.ToString(), "alarm-subscribers");

    private static string AnnouncementRoom =>
        TenantAwareHub.FormatTenantGroup(Tenant.ToString(), RealtimeGroups.TreatmentAnnouncements);

    private AlarmHub Hub(HubAuthorization? granted = null, bool connectionAborted = false)
    {
        _tokenAuthorizer
            .Setup(a => a.AuthorizeInstanceKey(InstanceKeyHash, Tenant))
            .Returns(Authorization(HubCredentialKind.Infrastructure));

        var httpContext = new DefaultHttpContext { RequestServices = new ServiceCollection().BuildServiceProvider() };
        httpContext.SetTenantContext(new TenantContext(Tenant, "default", "Default", IsActive: true, IsDemo: false));
        var features = new FeatureCollection();
        features.Set<IHttpContextFeature>(new TestHttpContextFeature { HttpContext = httpContext });

        var context = new Mock<HubCallerContext>();
        context.SetupGet(c => c.ConnectionId).Returns("bridge");
        context.SetupGet(c => c.Features).Returns(features);
        context.SetupGet(c => c.Items).Returns(new Dictionary<object, object?>());
        context.SetupGet(c => c.ConnectionAborted).Returns(new CancellationToken(connectionAborted));
        if (granted is not null) HubAuthorizationState.Grant(context.Object, granted);

        var groups = new Mock<IGroupManager>();
        groups
            .Setup(g => g.AddToGroupAsync("bridge", It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Callback<string, string, CancellationToken>((_, group, _) => _calls.Add($"join {group}"))
            .Returns(Task.CompletedTask);

        var caller = new Mock<ISingleClientProxy>();
        caller
            .Setup(c => c.SendCoreAsync(It.IsAny<string>(), It.IsAny<object?[]>(), It.IsAny<CancellationToken>()))
            .Callback<string, object?[], CancellationToken>((method, args, _) =>
            {
                _calls.Add($"send {method}");
                _sentToCaller.Add((method, args));
            })
            .Returns(Task.CompletedTask);
        var clients = new Mock<IHubCallerClients>();
        clients.SetupGet(c => c.Caller).Returns(caller.Object);
        clients.Setup(c => c.Group(It.IsAny<string>())).Returns(Mock.Of<IClientProxy>());

        return new AlarmHub(NullLogger<AlarmHub>.Instance, _tokenAuthorizer.Object, _ackHandler.Object, _relay.Object, _overlayAlarms)
        {
            Context = context.Object,
            Groups = groups.Object,
            Clients = clients.Object,
        };
    }

    private static bool Succeeded(object result) =>
        (bool)result.GetType().GetProperty("success")!.GetValue(result)!;

    [Fact]
    public async Task A_subscriber_hears_the_sounding_alarm_after_it_joins_the_room()
    {
        _relay.Setup(r => r.HighestAlarmingAsync(It.IsAny<CancellationToken>())).ReturnsAsync(Sounding);

        var result = await Hub().Subscribe(new AlarmSubscribeRequest { Secret = InstanceKeyHash });

        Succeeded(result).Should().BeTrue();
        _calls.Should().Equal($"join {AlarmRoom}", $"join {AnnouncementRoom}", "send engine_urgent_alarm");
        _sentToCaller.Single().Args.Should().Equal(Sounding.Notify);
    }

    [Theory]
    [InlineData(Scope.TreatmentsRead, false, true)]
    [InlineData(Scope.TreatmentsRead, true, false)]
    [InlineData(Scope.AlertsRead, false, false)]
    public async Task Only_a_subscriber_that_may_read_treatments_hears_what_people_write_as_one(
        string besideGlucose, bool historyClamped, bool hears)
    {
        var member = new HubAuthorization(
            Tenant, Scope.Normalize([Scope.GlucoseRead, besideGlucose]), HubCredentialKind.Subject, Guid.NewGuid(), historyClamped);

        var result = await Hub(member).Subscribe(new AlarmSubscribeRequest());

        Succeeded(result).Should().BeTrue();
        _calls.Contains($"join {AnnouncementRoom}").Should().Be(hears);
    }

    [Fact]
    public async Task A_subscriber_hears_nothing_when_nothing_sounds()
    {
        _relay.Setup(r => r.HighestAlarmingAsync(It.IsAny<CancellationToken>())).ReturnsAsync((EngineAlarm?)null);

        var result = await Hub().Subscribe(new AlarmSubscribeRequest { Secret = InstanceKeyHash });

        Succeeded(result).Should().BeTrue();
        _sentToCaller.Should().BeEmpty();
    }

    [Theory]
    [MemberData(nameof(StoreFailureTests.StoreFailures), MemberType = typeof(StoreFailureTests))]
    public async Task A_replay_that_fails_still_reports_the_subscribe_as_successful(Exception failure)
    {
        _relay.Setup(r => r.HighestAlarmingAsync(It.IsAny<CancellationToken>())).ThrowsAsync(failure);

        var result = await Hub().Subscribe(new AlarmSubscribeRequest { Secret = InstanceKeyHash });

        Succeeded(result).Should().BeTrue();
        _calls.Should().Equal($"join {AlarmRoom}", $"join {AnnouncementRoom}");
    }

    [Fact]
    public async Task A_replay_cancelled_by_the_closing_connection_still_reports_the_subscribe_as_successful()
    {
        _relay
            .Setup(r => r.HighestAlarmingAsync(It.IsAny<CancellationToken>()))
            .ThrowsAsync(new OperationCanceledException());

        var result = await Hub(connectionAborted: true).Subscribe(new AlarmSubscribeRequest { Secret = InstanceKeyHash });

        Succeeded(result).Should().BeTrue();
    }

    [Fact]
    public async Task A_replay_cancelled_while_the_connection_lives_is_not_swallowed()
    {
        _relay
            .Setup(r => r.HighestAlarmingAsync(It.IsAny<CancellationToken>()))
            .ThrowsAsync(new OperationCanceledException());

        var attempt = () => Hub().Subscribe(new AlarmSubscribeRequest { Secret = InstanceKeyHash });

        await attempt.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task A_replay_failing_in_a_way_the_hub_has_no_answer_for_is_not_swallowed()
    {
        _relay
            .Setup(r => r.HighestAlarmingAsync(It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidCastException("defect"));

        var attempt = () => Hub().Subscribe(new AlarmSubscribeRequest { Secret = InstanceKeyHash });

        await attempt.Should().ThrowAsync<InvalidCastException>();
    }

    [Theory]
    [MemberData(nameof(StoreFailureTests.StoreFailures), MemberType = typeof(StoreFailureTests))]
    public async Task A_subscribe_whose_credential_check_fails_is_answered_as_failed(Exception failure)
    {
        _tokenAuthorizer
            .Setup(a => a.AuthorizeTokenAsync("jwt", Tenant, Scope.GlucoseRead))
            .ThrowsAsync(failure);

        var result = await Hub().Subscribe(new AlarmSubscribeRequest { JwtToken = "jwt" });

        Succeeded(result).Should().BeFalse();
        _calls.Should().BeEmpty();
    }

    [Fact]
    public async Task A_subscribe_failing_in_a_way_the_hub_has_no_answer_for_is_not_swallowed()
    {
        _tokenAuthorizer
            .Setup(a => a.AuthorizeTokenAsync("jwt", Tenant, Scope.GlucoseRead))
            .ThrowsAsync(new InvalidCastException("defect"));

        var attempt = () => Hub().Subscribe(new AlarmSubscribeRequest { JwtToken = "jwt" });

        await attempt.Should().ThrowAsync<InvalidCastException>();
    }

    [Theory]
    [MemberData(nameof(StoreFailureTests.StoreFailures), MemberType = typeof(StoreFailureTests))]
    public async Task An_ack_that_fails_is_answered_with_a_failed_confirmation(Exception failure)
    {
        _ackHandler
            .Setup(h => h.AckAsync(2, "default", 1_000, It.IsAny<AlertActor?>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(failure);

        await Hub(Authorization(HubCredentialKind.Infrastructure)).Ack(2, "default", 1_000);

        _sentToCaller.Should().ContainSingle(s => s.Method == "ackConfirm");
    }

    [Fact]
    public async Task An_ack_failing_in_a_way_the_hub_has_no_answer_for_is_not_swallowed()
    {
        _ackHandler
            .Setup(h => h.AckAsync(2, "default", 1_000, It.IsAny<AlertActor?>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidCastException("defect"));

        var attempt = () => Hub(Authorization(HubCredentialKind.Infrastructure)).Ack(2, "default", 1_000);

        await attempt.Should().ThrowAsync<InvalidCastException>();
        _sentToCaller.Should().BeEmpty();
    }

    [Fact]
    public async Task The_bridge_is_told_the_sounding_alarm_for_a_socket_that_subscribes_later()
    {
        _relay.Setup(r => r.HighestAlarmingAsync(It.IsAny<CancellationToken>())).ReturnsAsync(Sounding);

        var current = await Hub(Authorization(HubCredentialKind.Infrastructure)).CurrentAlarm();

        current.Should().BeSameAs(Sounding.Notify);
    }

    [Fact]
    public async Task Only_the_bridge_may_ask_for_the_sounding_alarm()
    {
        _relay.Setup(r => r.HighestAlarmingAsync(It.IsAny<CancellationToken>())).ReturnsAsync(Sounding);

        var attempt = () => Hub(Authorization(HubCredentialKind.Subject)).CurrentAlarm();

        await attempt.Should().ThrowAsync<HubException>();
        _relay.Verify(r => r.HighestAlarmingAsync(It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public void The_bridge_is_told_what_sounds_in_its_tenant_and_whether_its_web_overlay_was_cleared()
    {
        var bridge = Hub(Authorization(HubCredentialKind.Infrastructure));
        var alarm = new NotificationBase { Level = 1, Title = "High" };

        _overlayAlarms.Raised(Guid.NewGuid(), new NotificationBase { Level = 2, Title = "Another tenant's" });
        bridge.OverlayAlarms().Should().BeEquivalentTo(new OverlayAlarms(Cleared: false, []));
        _overlayAlarms.Raised(Tenant, alarm);
        bridge.OverlayAlarms().Sounding.Should().ContainSingle().Which.Should().BeEquivalentTo(alarm);
        _overlayAlarms.Cleared(Tenant, new NotificationBase { Clear = true });
        bridge.OverlayAlarms().Should().BeEquivalentTo(new OverlayAlarms(Cleared: true, []));
    }

    /// <summary>It cannot know which it has heard, so it may not take one it heard for a new alarm.</summary>
    [Fact]
    public async Task A_subscriber_is_sent_no_v2_alarm_unasked()
    {
        _overlayAlarms.Raised(Tenant, new NotificationBase { Level = 2, Title = "Urgent low" });

        await Hub().Subscribe(new AlarmSubscribeRequest { Secret = InstanceKeyHash });

        _sentToCaller.Should().BeEmpty();
    }

    [Fact]
    public void Only_the_bridge_may_ask_what_the_web_overlay_was_sent()
    {
        var attempt = () => Hub(Authorization(HubCredentialKind.Subject)).OverlayAlarms();

        attempt.Should().Throw<HubException>();
    }

    [Theory]
    [InlineData("0192a3b4-0000-7000-8000-000000000001")]
    [InlineData("default")]
    public async Task An_ack_goes_through_the_alarm_ack_handler(string group)
    {
        _ackHandler
            .Setup(h => h.AckAsync(2, group, 1_800_000, It.IsAny<AlertActor?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new NotificationAckResponse { Success = true, Message = "snoozed", Timestamp = 1 });

        await Hub(Authorization(HubCredentialKind.Infrastructure)).Ack(2, group, 1_800_000);

        _ackHandler.Verify(h => h.AckAsync(2, group, 1_800_000, It.IsAny<AlertActor?>(), It.IsAny<CancellationToken>()), Times.Once);
        _sentToCaller.Should().ContainSingle(s => s.Method == "ackConfirm");
    }

    private async Task<AlertActor?> AckedForAsync(HubCredentialKind connection, AlarmAckSubscriber subscriber)
    {
        AlertActor? actingFor = null;
        _ackHandler
            .Setup(h => h.AckAsync(2, "group", 60_000, It.IsAny<AlertActor?>(), It.IsAny<CancellationToken>()))
            .Callback<int, string, int, AlertActor?, CancellationToken>((_, _, _, actor, _) => actingFor = actor)
            .ReturnsAsync(new NotificationAckResponse { Success = true, Message = "snoozed", Timestamp = 1 });

        await Hub(Authorization(connection)).AckFor(2, "group", 60_000, subscriber);

        _ackHandler.Verify(
            h => h.AckAsync(2, "group", 60_000, It.IsAny<AlertActor?>(), It.IsAny<CancellationToken>()), Times.Once);
        return actingFor;
    }

    [Fact]
    public async Task The_bridge_acks_for_the_member_and_grant_its_subscriber_was_admitted_with()
    {
        var subject = Guid.NewGuid();
        var grant = Guid.NewGuid();

        (await AckedForAsync(HubCredentialKind.Infrastructure, new AlarmAckSubscriber { SubjectId = subject, GrantId = grant }))
            .Should().Be(new AlertActor(AlertActorKind.Member, subject, GrantId: grant));
    }

    [Fact]
    public async Task The_bridge_acks_for_the_app_of_a_subscriber_with_a_grant_and_no_member()
    {
        var grant = Guid.NewGuid();

        (await AckedForAsync(HubCredentialKind.Infrastructure, new AlarmAckSubscriber { GrantId = grant }))
            .Should().Be(new AlertActor(AlertActorKind.App, grant));
    }

    [Fact]
    public async Task The_bridge_acks_for_a_Nightscout_client_whose_credential_names_no_member_and_no_grant()
    {
        (await AckedForAsync(HubCredentialKind.Infrastructure, new AlarmAckSubscriber()))
            .Should().Be(new AlertActor(AlertActorKind.NightscoutClient, null));
    }

    [Fact]
    public async Task A_connection_that_is_not_the_bridge_acks_as_itself_whoever_it_names()
    {
        (await AckedForAsync(HubCredentialKind.Subject, new AlarmAckSubscriber { SubjectId = Guid.NewGuid(), GrantId = Guid.NewGuid() }))
            .Should().BeNull();
    }

    [Fact]
    public async Task The_bridge_naming_no_subscriber_is_refused_with_a_hub_error_and_nothing_is_snoozed()
    {
        var attempt = () => Hub(Authorization(HubCredentialKind.Infrastructure)).AckFor(2, "group", 60_000, null);

        await attempt.Should().ThrowAsync<HubException>().WithMessage("*subscriber*");
        _ackHandler.VerifyNoOtherCalls();
    }
}
