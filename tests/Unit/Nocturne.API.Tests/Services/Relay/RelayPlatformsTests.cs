using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.API.Controllers.V4.Platform;
using Nocturne.API.Models.Relay;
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

    /// <summary>The judgement is kept for a while, so a counted send has to drop it.</summary>
    [Fact]
    public async Task The_third_failed_send_in_a_row_holds_the_relay_for_the_very_next_send()
    {
        await _rig.ConnectAsync();
        var replica = Replica();
        for (var failed = 1; failed < RelayHealth.FailedSendsDown; failed++)
            await replica.RecordSendAsync(delivered: false, CancellationToken.None);
        (await replica.CurrentAsync(CancellationToken.None)).Hold.Should().NotBe(RelayHold.SendsFailing);

        await replica.RecordSendAsync(delivered: false, CancellationToken.None);

        (await replica.CurrentAsync(CancellationToken.None)).Hold.Should().Be(RelayHold.SendsFailing);
    }

    /// <summary>A read that began before the third failure was counted may not serve the sends after it.</summary>
    [Fact]
    public async Task A_read_that_a_counted_send_overlaps_answers_its_caller_and_is_not_kept()
    {
        await _rig.ConnectAsync();
        var read = new TaskCompletionSource();
        var release = new TaskCompletionSource();
        var hold = true;
        var store = new Moq.Mock<IRelayRegistrationStore>();
        store.Setup(s => s.ReadSummaryAsync(Moq.It.IsAny<CancellationToken>())).Returns(async (CancellationToken ct) =>
        {
            var summary = await _rig.Store.ReadSummaryAsync(ct);
            if (hold)
            {
                read.SetResult();
                await release.Task;
            }

            return summary;
        });
        store.Setup(s => s.RecordSendAsync(Moq.It.IsAny<bool>(), Moq.It.IsAny<DateTimeOffset>(), Moq.It.IsAny<CancellationToken>()))
            .Returns((bool delivered, DateTimeOffset at, CancellationToken ct) => _rig.Store.RecordSendAsync(delivered, at, ct));
        var replica = new RelayHealthService(store.Object, _rig.Entitlements, _rig.Time, NullLogger<RelayHealthService>.Instance);

        var overlapped = replica.CurrentAsync(CancellationToken.None);
        await read.Task;
        for (var failed = 0; failed < RelayHealth.FailedSendsDown; failed++)
            await replica.RecordSendAsync(delivered: false, CancellationToken.None);
        hold = false;
        release.SetResult();

        (await overlapped).Hold.Should().NotBe(RelayHold.SendsFailing);
        (await replica.CurrentAsync(CancellationToken.None)).Hold.Should().Be(RelayHold.SendsFailing);
    }

    [Fact]
    public async Task The_first_read_names_the_platforms_for_a_store_that_then_fails_also_when_a_drop_overlaps_it()
    {
        await _rig.ConnectAsync();
        await HeartbeatAsync(["discord", "telegram"], ["discord"]);
        RelayHealthService replica = null!;
        var failing = false;
        var store = new Moq.Mock<IRelayRegistrationStore>();
        store.Setup(s => s.ReadSummaryAsync(Moq.It.IsAny<CancellationToken>())).Returns(async (CancellationToken ct) =>
        {
            if (failing)
                throw new StoreDown();
            var summary = await _rig.Store.ReadSummaryAsync(ct);
            replica.Invalidate();
            return summary;
        });
        replica = new RelayHealthService(store.Object, _rig.Entitlements, _rig.Time, NullLogger<RelayHealthService>.Instance);
        await replica.CurrentAsync(CancellationToken.None);

        failing = true;
        var health = await replica.CurrentAsync(CancellationToken.None);

        health.Delivers.Should().BeFalse("the overlapped read is not kept");
        health.IsRelayed(ChannelType.TelegramDm).Should().BeFalse();
    }

    [Fact]
    public async Task A_send_that_cannot_be_counted_does_not_stop_its_caller()
    {
        var store = new Moq.Mock<IRelayRegistrationStore>();
        store.Setup(s => s.RecordSendAsync(Moq.It.IsAny<bool>(), Moq.It.IsAny<DateTimeOffset>(), Moq.It.IsAny<CancellationToken>()))
            .ThrowsAsync(new StoreDown());
        var replica = new RelayHealthService(store.Object, _rig.Entitlements, _rig.Time, NullLogger<RelayHealthService>.Instance);

        var count = () => replica.RecordSendAsync(delivered: false, CancellationToken.None);

        await count.Should().NotThrowAsync("the fallback of the alert comes after the count");
    }

    [Fact]
    public async Task A_judgement_from_a_time_still_to_come_is_not_kept_after_the_clock_is_set_back()
    {
        await _rig.ConnectAsync();
        var now = _rig.Time.GetUtcNow();
        var clock = new Moq.Mock<TimeProvider>();
        clock.Setup(c => c.GetUtcNow()).Returns(() => now);
        var store = new Moq.Mock<IRelayRegistrationStore>();
        store.Setup(s => s.ReadSummaryAsync(Moq.It.IsAny<CancellationToken>()))
            .Returns((CancellationToken ct) => _rig.Store.ReadSummaryAsync(ct));
        var replica = new RelayHealthService(store.Object, _rig.Entitlements, clock.Object, NullLogger<RelayHealthService>.Instance);
        await replica.CurrentAsync(CancellationToken.None);

        now = now.AddMinutes(-10);
        await replica.CurrentAsync(CancellationToken.None);

        store.Verify(s => s.ReadSummaryAsync(Moq.It.IsAny<CancellationToken>()), Moq.Times.Exactly(2));
    }
}
