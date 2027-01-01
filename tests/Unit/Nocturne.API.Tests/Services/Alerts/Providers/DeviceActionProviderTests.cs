using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Nocturne.API.Hubs;
using Nocturne.API.Services.Alerts.Providers;
using Nocturne.API.Services.Realtime;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Alerts;
using Nocturne.Core.Models.ClientDevices;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Tests.Shared.Infrastructure;
using Nocturne.Tests.Shared.Logging;
using Xunit;

namespace Nocturne.API.Tests.Services.Alerts.Providers;

[Trait("Category", "Unit")]
public class DeviceActionProviderTests
{
    private static AlertPayload Payload(Guid? tenantId = null) => new()
    {
        AlertType = AlertConditionType.Threshold,
        RuleName = "Urgent Low",
        GlucoseValue = 54,
        Trend = "SingleDown",
        TrendRate = -2,
        ReadingTimestamp = DateTime.UtcNow,
        ExcursionId = Guid.NewGuid(),
        InstanceId = Guid.NewGuid(),
        TenantId = tenantId ?? Guid.NewGuid(),
        SubjectName = "Rhys",
        ActiveExcursionCount = 1,
        Severity = AlertRuleSeverity.Critical,
    };

    private static readonly Guid Tenant = Guid.Parse("cccccccc-cccc-cccc-cccc-cccccccccccc");

    private const string Notify = "{\"capabilities\":[\"notify\"]}";

    private readonly IDbContextFactory<NocturneDbContext> _factory =
        TestDbContextFactory.ForInMemoryDatabase($"device_action_{Guid.NewGuid()}", Tenant);
    private readonly ClientDeviceConnections _connections = new();

    private DeviceActionProvider CreateProvider(
        Mock<ISignalRBroadcastService> broadcast, TimeProvider? time = null, ILogger<DeviceActionProvider>? logger = null)
        => DeviceActionProviders.Build(_factory.AsNocturneFactory(), broadcast.Object, _connections, time, logger);

    [Theory]
    [InlineData(null, DeviceActionOutcome.NotSetUp)]
    [InlineData(DeviceCapabilities.Notify, DeviceActionOutcome.NotSetUp)]
    [InlineData(DeviceCapabilities.Torch, DeviceActionOutcome.LeftToLocalEngine)]
    internal async Task SendAsync_leaves_an_alert_to_a_local_engine_only_where_a_device_that_can_act_on_it_is_set_up(
        string? capability, DeviceActionOutcome expected)
    {
        if (capability is not null)
            DeviceActionProviders.Register(_factory, Tenant, DeviceKinds.Prelude, capabilities: [capability]);
        var broadcast = new Mock<ISignalRBroadcastService>();

        var outcome = await CreateProvider(broadcast).SendAsync(
            DeviceKinds.Prelude, Payload(Tenant), "{\"capabilities\":[\"torch\"]}", default);

        outcome.Should().Be(expected);
        broadcast.Verify(b => b.BroadcastDeviceActionAsync(It.IsAny<DeviceActionIntent>()), Times.Never);
    }

    /// <summary>The read of the devices only records the outcome, so nothing about it may touch the push.</summary>
    [Theory]
    [InlineData("slow")]
    [InlineData("a defect")]
    [InlineData("the caller stopped")]
    public async Task SendAsync_pushes_before_it_reads_the_devices_and_whatever_that_read_does(string read)
    {
        var broadcast = new Mock<ISignalRBroadcastService>();
        using var caller = new CancellationTokenSource();
        var pushedBeforeTheRead = false;
        var contexts = new Mock<INocturneDbContextFactory>();
        contexts.Setup(c => c.CreateAsync(It.IsAny<CancellationToken>())).Returns(async (CancellationToken ct) =>
        {
            pushedBeforeTheRead = broadcast.Invocations.Count == 1;
            if (read == "a defect")
                throw new InvalidOperationException("No tenant");
            if (read == "the caller stopped")
                await caller.CancelAsync();
            await Task.Delay(Timeout.Infinite, ct);
            throw new InvalidOperationException("The delay ends only by its token");
        });

        var outcome = await DeviceActionProviders.Build(contexts.Object, broadcast.Object)
            .SendAsync(DeviceKinds.Companion, Payload(Tenant), Notify, caller.Token)
            .WaitAsync(TimeSpan.FromSeconds(20));

        pushedBeforeTheRead.Should().BeTrue();
        outcome.Should().Be(DeviceActionOutcome.Unconfirmed);
    }

    [Theory]
    [InlineData("it can do what is asked", true)]
    [InlineData("it can do none of what is asked", false)]
    [InlineData("its owner muted the alert", false)]
    [InlineData("its owner muted another alert", true)]
    public async Task SendAsync_is_sent_only_to_a_connected_device_that_alerts_for_it(string device, bool sent)
    {
        var owner = Guid.NewGuid();
        var payload = Payload(Tenant);
        _connections.Add(
            Tenant,
            DeviceActionProviders.Register(
                _factory, Tenant, DeviceKinds.Companion, owner,
                device == "it can do none of what is asked" ? [DeviceCapabilities.TrayFlash] : null),
            "c1");
        if (device.Contains("muted"))
        {
            await using var db = await _factory.CreateDbContextAsync();
            db.AlertExcursionMutes.Add(new AlertExcursionMuteEntity
            {
                Id = Guid.NewGuid(),
                TenantId = Tenant,
                SubjectId = owner,
                AlertExcursionId = device == "its owner muted the alert" ? payload.ExcursionId : Guid.NewGuid(),
            });
            await db.SaveChangesAsync();
        }

        var outcome = await CreateProvider(new Mock<ISignalRBroadcastService>())
            .SendAsync(DeviceKinds.Companion, payload, Notify, default);

        outcome.Should().Be(sent ? DeviceActionOutcome.Sent : DeviceActionOutcome.NotConnected);
    }

    [Fact]
    public async Task SendAsync_broadcasts_intent_for_push_mode_kind()
    {
        var broadcast = new Mock<ISignalRBroadcastService>();
        DeviceActionIntent? captured = null;
        broadcast
            .Setup(b => b.BroadcastDeviceActionAsync(It.IsAny<DeviceActionIntent>()))
            .Callback<DeviceActionIntent>(i => captured = i)
            .Returns(Task.CompletedTask);
        var provider = CreateProvider(broadcast);
        var payload = Payload();

        await provider.SendAsync(
            DeviceKinds.Companion, payload, "{\"capabilities\":[\"notify\",\"tray_flash\"]}", default);

        captured.Should().NotBeNull();
        captured!.Intent.Should().Be("opened");
        captured.TargetKind.Should().Be(DeviceKinds.Companion);
        captured.ExcursionId.Should().Be(payload.ExcursionId);
        captured.RuleName.Should().Be("Urgent Low");
        captured.Severity.Should().Be(AlertRuleSeverity.Critical);
        captured.GlucoseValue.Should().Be(54);
        captured.Trend.Should().Be("SingleDown");
        captured.Capabilities.Should().BeEquivalentTo(["notify", "tray_flash"]);
    }

    [Fact]
    public async Task SendAsync_pushes_nothing_for_an_unknown_kind_and_logs_nothing_of_it()
    {
        var broadcast = new Mock<ISignalRBroadcastService>();
        var logger = new ListLogger<DeviceActionProvider>();
        var provider = CreateProvider(broadcast, logger: logger);
        var payload = Payload();

        var outcome = await provider.SendAsync("s3cret-host.example\ns3cret-topic", payload, null, default);

        outcome.Should().Be(DeviceActionOutcome.UnknownKind);
        logger.Warnings.Should().ContainSingle().Which.Should().Contain(payload.InstanceId.ToString()).And.NotContain("\n");
        logger.Text.Should().NotContain(text => text.Contains("s3cret"));
        broadcast.Verify(b => b.BroadcastDeviceActionAsync(It.IsAny<DeviceActionIntent>()), Times.Never);
    }

    [Theory]
    [InlineData("nothing", false)]
    [InlineData("the device", true)]
    [InlineData("another app of the site", false)]
    [InlineData("a device of another kind", false)]
    [InlineData("another site", false)]
    [InlineData("the device, then it left", false)]
    [InlineData("the device twice, then one left", true)]
    public async Task SendAsync_is_sent_only_while_a_device_of_the_kind_is_connected(string connected, bool sent)
    {
        var companion = DeviceActionProviders.Register(_factory, Tenant, DeviceKinds.Companion);
        var prelude = DeviceActionProviders.Register(_factory, Tenant, DeviceKinds.Prelude);
        switch (connected)
        {
            case "the device": _connections.Add(Tenant, companion, "c1"); break;
            case "another app of the site": _connections.Add(Tenant, Guid.NewGuid(), "c1"); break;
            case "a device of another kind": _connections.Add(Tenant, prelude, "c1"); break;
            case "another site": _connections.Add(Guid.NewGuid(), companion, "c1"); break;
            case "the device, then it left":
                _connections.Add(Tenant, companion, "c1");
                _connections.Remove(Tenant, companion, "c1");
                break;
            case "the device twice, then one left":
                _connections.Add(Tenant, companion, "c1");
                _connections.Add(Tenant, companion, "c2");
                _connections.Remove(Tenant, companion, "c1");
                break;
        }
        var broadcast = new Mock<ISignalRBroadcastService>();

        var outcome = await CreateProvider(broadcast).SendAsync(DeviceKinds.Companion, Payload(Tenant), Notify, default);

        outcome.Should().Be(sent ? DeviceActionOutcome.Sent : DeviceActionOutcome.NotConnected);
        broadcast.Verify(b => b.BroadcastDeviceActionAsync(It.IsAny<DeviceActionIntent>()), Times.Once);
    }

    [Fact]
    public async Task SendAsync_rate_limits_nudges_per_tenant_kind()
    {
        var broadcast = new Mock<ISignalRBroadcastService>();
        broadcast
            .Setup(b => b.BroadcastDeviceActionAsync(It.IsAny<DeviceActionIntent>()))
            .Returns(Task.CompletedTask);
        var provider = CreateProvider(broadcast);
        _connections.Add(Tenant, DeviceActionProviders.Register(_factory, Tenant, DeviceKinds.Companion), "c1");

        // Fire well past the window budget for the same tenant+kind.
        for (var i = 0; i < DeviceActionProvider.MaxNudgesPerWindow + 5; i++)
        {
            var outcome = await provider.SendAsync(
                DeviceKinds.Companion, Payload(Tenant), Notify, default);
            outcome.Should().Be(
                i < DeviceActionProvider.MaxNudgesPerWindow ? DeviceActionOutcome.Sent : DeviceActionOutcome.NotConnected,
                "an over-budget alert reaches a connected device only with its next snapshot");
        }

        // Only the window budget is broadcast live; the rest are suppressed (snapshot still delivers).
        broadcast.Verify(
            b => b.BroadcastDeviceActionAsync(It.IsAny<DeviceActionIntent>()),
            Times.Exactly(DeviceActionProvider.MaxNudgesPerWindow));
    }

    [Fact]
    public async Task SendAsync_rate_limit_of_one_tenant_leaves_another_tenants_alert()
    {
        var broadcast = new Mock<ISignalRBroadcastService>();
        var provider = CreateProvider(
            broadcast, new FakeTimeProvider(new DateTimeOffset(2026, 3, 4, 5, 0, 0, TimeSpan.Zero)));
        var busy = Payload(Guid.NewGuid());
        var other = Payload(Guid.NewGuid());
        for (var i = 0; i < DeviceActionProvider.MaxNudgesPerWindow + 1; i++)
            await provider.SendAsync(DeviceKinds.Companion, busy, null, default);

        await provider.SendAsync(DeviceKinds.Companion, other, null, default);

        broadcast.Verify(
            b => b.BroadcastDeviceActionAsync(It.Is<DeviceActionIntent>(i => i.ExcursionId == other.ExcursionId)), Times.Once);
    }

    [Fact]
    public async Task SendAsync_restores_the_nudge_budget_when_the_window_rolls_over()
    {
        var broadcast = new Mock<ISignalRBroadcastService>();
        broadcast
            .Setup(b => b.BroadcastDeviceActionAsync(It.IsAny<DeviceActionIntent>()))
            .Returns(Task.CompletedTask);
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 3, 4, 5, 0, 0, TimeSpan.Zero));
        var provider = CreateProvider(broadcast, time);
        var payload = Payload(Guid.NewGuid());

        async Task SpendBudgetAsync()
        {
            for (var i = 0; i < DeviceActionProvider.MaxNudgesPerWindow + 1; i++)
                await provider.SendAsync(DeviceKinds.Companion, payload, Notify, default);
        }

        await SpendBudgetAsync();
        time.Advance(TimeSpan.FromSeconds(60));
        await SpendBudgetAsync();

        broadcast.Verify(
            b => b.BroadcastDeviceActionAsync(It.IsAny<DeviceActionIntent>()),
            Times.Exactly(DeviceActionProvider.MaxNudgesPerWindow * 2));
    }
}
