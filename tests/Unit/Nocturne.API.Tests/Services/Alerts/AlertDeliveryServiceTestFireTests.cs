using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.API.Services.Alerts;
using Nocturne.API.Services.Realtime;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Alerts;
using Nocturne.Core.Models.ClientDevices;
using Nocturne.Infrastructure.Data;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;
using Nocturne.Infrastructure.Data.Repositories;

namespace Nocturne.API.Tests.Services.Alerts;

/// <summary>
/// Covers the test-fire excursion window for <c>device_action</c> channels: push-mode devices
/// actuate from the active-intents snapshot (which admits excursions with a future EndedAt), so a
/// test fire with a device_action channel must get a short future end instead of ending
/// immediately — otherwise it reports Delivered but can never actuate.
/// </summary>
[Trait("Category", "Unit")]
public class AlertDeliveryServiceTestFireTests
{
    private static readonly Guid Tenant = Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa");

    private static (AlertDeliveryService service, IDbContextFactory<NocturneDbContext> factory) CreateService(
        IEngineAlarmRelay? alarmRelay = null, ISignalRBroadcastService? broadcast = null, bool isDemo = false)
    {
        var factory = TestDbContextFactory.ForInMemoryDatabase($"test_fire_{Guid.NewGuid()}", Tenant);
        var tenantAccessor = SettableTenantAccessor.Resolved(Tenant, isDemo: isDemo);
        // Empty provider: every channel provider resolves to null, so dispatch is a no-op.
        var serviceProvider = new ServiceCollection().BuildServiceProvider();
        var service = DeliveryServices.Build(
            factory.AsNocturneFactory(),
            tenantAccessor,
            providers: serviceProvider,
            broadcast: broadcast,
            alarmRelay: alarmRelay);
        return (service, factory);
    }

    private static AlertPayload Payload() => new()
    {
        AlertType = AlertConditionType.Threshold,
        RuleName = "[Test] Low",
        Severity = AlertRuleSeverity.Warning,
        TenantId = Tenant,
        GlucoseValue = null,
        Trend = null,
        TrendRate = null,
        ReadingTimestamp = DateTime.UtcNow,
        SubjectName = "Test fire",
        ExcursionId = Guid.Empty,
        InstanceId = Guid.Empty,
        ActiveExcursionCount = 0,
    };

    private static AlertRuleChannelSnapshot Channel(ChannelType type, string destination) =>
        new(Guid.NewGuid(), Guid.NewGuid(), type, destination, null, 0);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TestFire_with_device_action_channel_leaves_excursion_open_into_the_future(bool besideAnotherChannel)
    {
        var (service, factory) = CreateService();
        var before = DateTime.UtcNow;
        List<AlertRuleChannelSnapshot> channels = [Channel(ChannelType.DeviceAction, DeviceKinds.Companion)];
        if (besideAnotherChannel)
            channels.Insert(0, Channel(ChannelType.InApp, string.Empty));

        await service.TestFireAsync(
            Guid.NewGuid(),
            channels,
            Payload(),
            CancellationToken.None);

        await using var db = await factory.CreateDbContextAsync();
        var excursion = db.AlertExcursions.IgnoreQueryFilters().Single();
        excursion.EndedAt.Should().NotBeNull();
        excursion.EndedAt.Should().BeAfter(before, "the excursion must stay visible to the "
            + "active-intents snapshot for the test window");
        excursion.EndedAt.Should().Be(
            excursion.StartedAt + AlertDeliveryService.DeviceActionTestFireWindow);
    }

    [Fact]
    public async Task TestFire_without_device_action_channel_ends_excursion_immediately()
    {
        var (service, factory) = CreateService();

        await service.TestFireAsync(
            Guid.NewGuid(),
            [Channel(ChannelType.InApp, string.Empty)],
            Payload(),
            CancellationToken.None);

        await using var db = await factory.CreateDbContextAsync();
        var excursion = db.AlertExcursions.IgnoreQueryFilters().Single();
        excursion.EndedAt.Should().Be(excursion.StartedAt);
    }

    /// <summary>Alert history tells a test from a real alert by this mark.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_test_fire_marks_its_instance_and_its_deliveries_as_a_test(bool hasChannel)
    {
        var (service, factory) = CreateService();
        IReadOnlyList<AlertRuleChannelSnapshot> channels = hasChannel ? [Channel(ChannelType.InApp, string.Empty)] : [];

        var fired = await service.TestFireAsync(Guid.NewGuid(), channels, Payload(), CancellationToken.None);

        await using var db = await factory.CreateDbContextAsync();
        var instance = db.AlertInstances.IgnoreQueryFilters().Single();
        (instance.Id, instance.IsTest, instance.Status).Should().Be((fired.InstanceId, true, "test"));
        instance.ResolvedAt.Should().NotBeNull();
        db.AlertDeliveries.IgnoreQueryFilters().Single().IsTest.Should().BeTrue();
    }

    [Theory]
    [InlineData(ChannelType.Webhook)]
    [InlineData(ChannelType.DiscordChannel)]
    [InlineData(ChannelType.WhatsAppDm)]
    [InlineData(ChannelType.TelegramGroup)]
    public async Task A_demo_site_sends_nothing_outside_itself(ChannelType outside)
    {
        IReadOnlyList<AlertRuleChannelSnapshot> channels =
            [Channel(outside, "https://receiver.example/hook"), Channel(ChannelType.DeviceAction, DeviceKinds.Companion)];

        foreach (var (isDemo, notSent) in new[] { (true, new[] { 0 }), (false, []) })
        {
            var (service, factory) = CreateService(isDemo: isDemo);

            var fired = await service.TestFireAsync(Guid.NewGuid(), channels, Payload(), CancellationToken.None);
            var dryRun = await service.TestFireDryRunAsync(channels, Payload(), CancellationToken.None);

            fired.NotSent.Select(n => n.Index).Should().Equal(notSent);
            dryRun.Select(n => n.Index).Should().Equal(notSent);
            await using var db = await factory.CreateDbContextAsync();
            var row = db.AlertDeliveries.IgnoreQueryFilters().Single(d => d.ChannelType == outside);
            (row.LastError == AlertDeliveryService.DemoSendsNothingOutside).Should().Be(isDemo);
        }
    }

    [Fact]
    public async Task A_test_fire_never_alarms()
    {
        var alarmRelay = new Mock<IEngineAlarmRelay>(MockBehavior.Strict);
        var (service, _) = CreateService(alarmRelay.Object);
        IReadOnlyList<AlertRuleChannelSnapshot> channels = [Channel(ChannelType.InApp, Guid.NewGuid().ToString())];

        await service.TestFireAsync(Guid.NewGuid(), channels, Payload(), CancellationToken.None);
        await service.TestFireAsync(Guid.NewGuid(), [], Payload(), CancellationToken.None);
        await service.TestFireDryRunAsync(channels, Payload(), CancellationToken.None);

        alarmRelay.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_test_fire_of_a_saved_or_an_unsaved_rule_shows_once_in_the_web_app(bool saved)
    {
        var broadcast = new Mock<ISignalRBroadcastService>();
        var (service, _) = CreateService(broadcast: broadcast.Object);
        var payload = Payload();

        if (saved)
            await service.TestFireAsync(Guid.NewGuid(), [], payload, CancellationToken.None);
        else
            await service.TestFireDryRunAsync([], payload, CancellationToken.None);

        broadcast.Verify(b => b.BroadcastAlertEventAsync(HubEvent.AlertTestFire, payload), Times.Once);
        broadcast.VerifyNoOtherCalls();
    }
}
