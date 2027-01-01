using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.API.Hubs;
using Nocturne.API.Services.Alerts;
using Nocturne.API.Services.Alerts.Providers;
using Nocturne.API.Services.Realtime;
using Nocturne.API.Tests.Services.Alerts.Providers;
using Nocturne.API.Tests.Services.Alerts.Webhooks;
using Nocturne.API.Tests.Services.Relay;
using Nocturne.Core.Contracts.Notifications;
using Nocturne.Core.Models.Alerts;
using Nocturne.Core.Models.ClientDevices;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Tests.Shared.Infrastructure;
using Nocturne.Tests.Shared.Logging;
using Npgsql;

namespace Nocturne.API.Tests.Services.Alerts;

/// <summary>
/// The save of what became of a send fails after the provider took the alert, or refused it: the row
/// never says that an alert which went out failed, nothing is sent twice, and the next channel still goes.
/// </summary>
[Trait("Category", "Unit")]
public sealed class AlertDeliveryRecordTests
{
    private static readonly Guid Tenant = Guid.CreateVersion7();
    private static readonly Guid Member = Guid.CreateVersion7();
    private const string Instance = "ha-instance";

    /// <summary>Fails the first saves of an outcome on the rows of <see cref="Type"/>.</summary>
    private sealed class FailingOutcomes : SaveChangesInterceptor
    {
        public ChannelType Type { get; set; }

        public int Left { get; set; }

        public Action? OnFailure { get; set; }

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (Left > 0 && eventData.Context!.ChangeTracker.Entries<AlertDeliveryEntity>()
                    .Any(e => e.State == EntityState.Modified && e.Entity.ChannelType == Type))
            {
                Left--;
                OnFailure?.Invoke();
                throw new NpgsqlException("The connection was closed");
            }
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.FromResult(result);
        }
    }

    private readonly FailingOutcomes _failing = new();
    private readonly IDbContextFactory<NocturneDbContext> _factory;
    private readonly WebhookTestHarness.CapturingWebhookHandler _webhook = new();
    private readonly Mock<IInAppNotificationService> _inApp = new();
    private readonly Mock<ISignalRBroadcastService> _broadcast = new();
    private readonly Mock<IClientProxy> _homeAssistant = new();

    public AlertDeliveryRecordTests()
    {
        _factory = TestDbContextFactory.ForOptions(
            new DbContextOptionsBuilder<NocturneDbContext>()
                .UseInMemoryDatabase($"delivery_record_{Guid.NewGuid()}")
                .AddInterceptors(_failing)
                .Options,
            Tenant);
    }

    private static AlertRuleChannelSnapshot Channel(ChannelType type, int order = 0) => new(
        Guid.NewGuid(), Guid.NewGuid(), type, type switch
        {
            ChannelType.InApp => Member.ToString(),
            ChannelType.Webhook => WebhookTestHarness.Url,
            ChannelType.HomeAssistant => Instance,
            _ => DeviceKinds.Companion,
        }, null, order, type == ChannelType.DeviceAction ? """{"capabilities":["notify"]}""" : null);

    private readonly TestRelayGate _relay = TestRelayGate.Carrying(ChannelType.DiscordChannel);
    private readonly Mock<IRelayFallbackChannels> _fallback = new();
    private readonly ListLogger<AlertDeliveryService> _log = new();

    private AlertDeliveryService Service()
    {
        var clients = new Mock<IHubClients>();
        clients.Setup(c => c.Group(It.IsAny<string>())).Returns(_homeAssistant.Object);
        var hub = new Mock<IHubContext<HomeAssistantHub>>();
        hub.SetupGet(h => h.Clients).Returns(clients.Object);
        var connections = new HomeAssistantConnections();
        connections.Add(Tenant, Instance, "connection-1");

        return DeliveryServices.Build(
            _factory.AsNocturneFactory(),
            SettableTenantAccessor.Resolved(Tenant),
            providers: new ServiceCollection()
                .AddSingleton(typeof(ILogger<>), typeof(NullLogger<>))
                .AddSingleton(_inApp.Object)
                .AddSingleton<InAppProvider>()
                .AddSingleton(new WebhookProvider(
                    WebhookTestHarness.Sender(_webhook), WebhookTestHarness.Encryption(), NullLogger<WebhookProvider>.Instance))
                .AddSingleton(new HomeAssistantProvider(hub.Object, connections, NullLogger<HomeAssistantProvider>.Instance))
                .AddSingleton(DeviceActionProviders.WithCompanion(_factory, Tenant, _broadcast.Object))
                .BuildServiceProvider(),
            broadcast: _broadcast.Object,
            logger: _log,
            relay: _relay,
            fallback: _fallback.Object);
    }

    private int Sends(ChannelType type) => type switch
    {
        ChannelType.InApp => _inApp.Invocations.Count,
        ChannelType.Webhook => _webhook.Requests,
        ChannelType.HomeAssistant => _homeAssistant.Invocations.Count,
        _ => _broadcast.Invocations.Count(i => i.Method.Name == nameof(ISignalRBroadcastService.BroadcastDeviceActionAsync)),
    };

    private async Task<Dictionary<ChannelType, AlertDeliveryEntity>> DispatchAsync(
        AlertRuleChannelSnapshot[] channels, CancellationToken ct = default)
    {
        var excursion = new AlertExcursionEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = Tenant,
            AlertRuleId = Guid.NewGuid(),
            StartedAt = DateTime.UtcNow,
        };
        var instance = new AlertInstanceEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = Tenant,
            AlertExcursionId = excursion.Id,
            TriggeredAt = DateTime.UtcNow,
        };
        await using (var seed = await _factory.CreateDbContextAsync(CancellationToken.None))
        {
            seed.Subjects.Add(new SubjectEntity { Id = Member, Name = "Member" });
            seed.TenantMembers.Add(new TenantMemberEntity
            {
                Id = Guid.NewGuid(),
                TenantId = Tenant,
                SubjectId = Member,
                DirectPermissions = ["*"],
            });
            seed.AlertExcursions.Add(excursion);
            seed.AlertInstances.Add(instance);
            await seed.SaveChangesAsync(CancellationToken.None);
        }

        await Service().DispatchAsync(instance.Id, channels, new AlertPayload
        {
            AlertType = AlertConditionType.Threshold,
            RuleName = "Urgent low",
            Severity = AlertRuleSeverity.Critical,
            TenantId = Tenant,
            GlucoseValue = 52,
            Trend = null,
            TrendRate = null,
            ReadingTimestamp = DateTime.UtcNow,
            SubjectName = "Synthetic",
            ExcursionId = excursion.Id,
            InstanceId = instance.Id,
            ActiveExcursionCount = 1,
        }, ct);

        await using var db = await _factory.CreateDbContextAsync(CancellationToken.None);
        return await db.AlertDeliveries.IgnoreQueryFilters().ToDictionaryAsync(d => d.ChannelType, CancellationToken.None);
    }

    public static TheoryData<ChannelType> Channels =>
        [ChannelType.InApp, ChannelType.Webhook, ChannelType.HomeAssistant, ChannelType.DeviceAction];

    [Theory]
    [MemberData(nameof(Channels))]
    public async Task An_alert_that_was_sent_is_recorded_delivered_when_its_first_save_fails(ChannelType type)
    {
        (_failing.Type, _failing.Left) = (type, 1);

        var row = (await DispatchAsync([Channel(type)]))[type];

        (row.Status, row.LastError).Should().Be(("delivered", null));
        Sends(type).Should().Be(1);
        _failing.Left.Should().Be(0);
    }

    [Theory]
    [MemberData(nameof(Channels))]
    public async Task An_alert_that_was_sent_and_cannot_be_recorded_is_not_failed_and_the_next_channel_still_goes(ChannelType type)
    {
        (_failing.Type, _failing.Left) = (type, int.MaxValue);
        var next = type == ChannelType.Webhook ? ChannelType.InApp : ChannelType.Webhook;

        var rows = await DispatchAsync([Channel(type), Channel(next, order: 1)]);

        (rows[type].Status, rows[type].LastError).Should().Be(("pending", null));
        Sends(type).Should().Be(1);
        rows[next].Status.Should().Be("delivered");
    }

    [Fact]
    public async Task A_device_action_no_device_took_and_that_cannot_be_recorded_does_not_stop_the_next_channel()
    {
        (_failing.Type, _failing.Left) = (ChannelType.DeviceAction, int.MaxValue);
        var asksForNothing = Channel(ChannelType.DeviceAction) with { Metadata = null };

        var rows = await DispatchAsync([asksForNothing, Channel(ChannelType.Webhook, order: 1)]);

        rows[ChannelType.DeviceAction].Status.Should().Be("pending");
        rows[ChannelType.Webhook].Status.Should().Be("delivered");
    }

    [Fact]
    public async Task A_TV_listed_first_goes_out_after_the_channels_that_reach_a_person()
    {
        var before = -1;
        _broadcast.Setup(b => b.BroadcastDeviceActionAsync(It.IsAny<DeviceActionIntent>()))
            .Callback(() => before = _webhook.Requests)
            .Returns(Task.CompletedTask);
        var tv = Channel(ChannelType.DeviceAction) with { Destination = DeviceKinds.Tv };

        await DispatchAsync([tv, Channel(ChannelType.Webhook, order: 1)]);

        before.Should().Be(1);
    }

    [Fact]
    public async Task An_alert_that_was_sent_is_recorded_when_its_caller_stops()
    {
        using var stop = new CancellationTokenSource();
        (_failing.Type, _failing.Left, _failing.OnFailure) = (ChannelType.Webhook, 1, stop.Cancel);

        var rows = await DispatchAsync([Channel(ChannelType.Webhook)], stop.Token);

        rows[ChannelType.Webhook].Status.Should().Be("delivered");
    }

    [Fact]
    public async Task An_alert_that_was_not_sent_keeps_its_own_reason_when_its_first_save_fails()
    {
        (_failing.Type, _failing.Left) = (ChannelType.HomeAssistant, 1);
        var gone = Channel(ChannelType.HomeAssistant) with { Destination = "another-instance" };

        var row = (await DispatchAsync([gone]))[ChannelType.HomeAssistant];

        (row.Status, row.LastError).Should().Be(("failed", HomeAssistantProvider.NotConnected));
    }

    [Fact]
    public async Task A_fallback_that_fails_is_logged_and_left_to_the_sweep_and_the_next_channel_still_goes()
    {
        _relay.Health = TestRelayGate.NotReachableSince(DateTimeOffset.UtcNow.AddMinutes(-3));
        var failure = new NpgsqlException("The connection was closed");
        _fallback.Setup(f => f.ChannelsAsync(Tenant, It.IsAny<CancellationToken>())).ThrowsAsync(failure);
        var discord = Channel(ChannelType.Webhook) with { ChannelType = ChannelType.DiscordChannel, Destination = "1234567890" };

        var rows = await DispatchAsync([discord, Channel(ChannelType.Webhook, order: 1)]);

        (rows[ChannelType.DiscordChannel].Status, rows[ChannelType.DiscordChannel].FallbackReason)
            .Should().Be(("failed", "not_reachable"));
        _log.Entries.Should().ContainSingle(e => e.Level == LogLevel.Error && e.Exception == failure);
        rows[ChannelType.Webhook].Status.Should().Be("delivered");
    }
}
