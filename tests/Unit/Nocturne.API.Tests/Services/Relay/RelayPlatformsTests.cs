using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.API.Controllers.V4.Platform;
using Nocturne.API.Services.Platform;
using Nocturne.API.Services.Relay;
using Nocturne.Core.Models.Alerts;
using Xunit;

namespace Nocturne.API.Tests.Services.Relay;

/// <summary>
/// Which chat platforms the bot reaches through Nocturne Relay is stored on the registration, so
/// every replica, and a replica that just started, judges the same channels as relayed.
/// </summary>
[Trait("Category", "Unit")]
public sealed class RelayPlatformsTests : IAsyncLifetime
{
    private readonly RelayRig _rig = new();

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync() => await _rig.DisposeAsync();

    private RelayHealthService Replica() =>
        new(_rig.Store, _rig.Entitlements, _rig.Time, NullLogger<RelayHealthService>.Instance);

    private async Task HeartbeatAsync(string[] platforms, string[] relayPlatforms)
    {
        var replica = Replica();
        var controller = new SystemController(
            new BotHealthService(_rig.Time), new RelayChannelGate(replica), _rig.Store, replica,
            NullLogger<SystemController>.Instance)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() },
        };
        (await controller.Heartbeat(
                new HeartbeatRequest { Service = "bot", Platforms = platforms, RelayPlatforms = relayPlatforms },
                CancellationToken.None))
            .Should().BeOfType<OkResult>();
    }

    [Fact]
    public async Task A_replica_that_got_no_heartbeat_judges_the_platforms_another_one_was_told()
    {
        await _rig.ConnectAsync();
        await HeartbeatAsync(["discord", "slack"], ["discord", "telegram"]);

        var health = await Replica().CurrentAsync(CancellationToken.None);

        health.IsRelayed(ChannelType.DiscordDm).Should().BeTrue();
        health.IsRelayed(ChannelType.DiscordChannel).Should().BeTrue();
        health.IsRelayed(ChannelType.SlackChannel).Should().BeFalse();
        health.IsRelayed(ChannelType.TelegramGroup).Should().BeFalse("the bot does not run telegram");
        health.IsRelayed(ChannelType.Webhook).Should().BeFalse();
    }

    [Fact]
    public async Task Before_the_bot_reports_every_chat_platform_counts_as_relayed()
    {
        await _rig.ConnectAsync();

        var health = await Replica().CurrentAsync(CancellationToken.None);

        health.IsRelayed(ChannelType.DiscordDm).Should().BeTrue();
        health.IsRelayed(ChannelType.TelegramGroup).Should().BeTrue();
        health.IsRelayed(ChannelType.InApp).Should().BeFalse();
        health.IsRelayed(ChannelType.Webhook).Should().BeFalse();
    }

    [Fact]
    public async Task A_bot_that_reaches_nothing_through_the_relay_relays_nothing()
    {
        await _rig.ConnectAsync();
        await HeartbeatAsync(["discord"], []);

        var health = await Replica().CurrentAsync(CancellationToken.None);

        health.AnyRelayed.Should().BeFalse();
        health.IsRelayed(ChannelType.DiscordDm).Should().BeFalse();
    }

    [Fact]
    public async Task A_new_connect_forgets_the_platforms_of_the_last_one()
    {
        await _rig.ConnectAsync();
        await HeartbeatAsync(["discord"], []);
        await _rig.Connector.DisconnectAsync(CancellationToken.None);

        await _rig.ConnectAsync();

        (await Replica().CurrentAsync(CancellationToken.None)).IsRelayed(ChannelType.DiscordDm).Should().BeTrue();
    }

    private sealed class StoreDown : System.Data.Common.DbException;

    [Fact]
    public async Task A_registration_that_cannot_be_read_holds_the_platforms_last_read_and_never_throws()
    {
        await _rig.ConnectAsync();
        await HeartbeatAsync(["discord", "telegram"], ["discord"]);
        var failing = false;
        var store = new Moq.Mock<IRelayRegistrationStore>();
        store.Setup(s => s.ReadSummaryAsync(Moq.It.IsAny<CancellationToken>()))
            .Returns((CancellationToken ct) => failing ? throw new StoreDown() : _rig.Store.ReadSummaryAsync(ct));
        var replica = new RelayHealthService(store.Object, _rig.Entitlements, _rig.Time, NullLogger<RelayHealthService>.Instance);
        (await replica.CurrentAsync(CancellationToken.None)).IsRelayed(ChannelType.TelegramDm).Should().BeFalse();

        failing = true;
        _rig.Time.Advance(RelayHealthService.CacheFor);
        var health = await replica.CurrentAsync(CancellationToken.None);

        health.Delivers.Should().BeFalse();
        health.IsRelayed(ChannelType.DiscordDm).Should().BeTrue();
        health.IsRelayed(ChannelType.TelegramDm).Should().BeFalse();
    }
}
