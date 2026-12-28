using System.Text.Json;
using Microsoft.Extensions.Time.Testing;
using Nocturne.API.Models.Relay;
using Nocturne.API.Services.Platform;
using Nocturne.API.Services.Relay;
using Nocturne.Core.Models.Alerts;

namespace Nocturne.API.Tests.Services.Platform;

[Trait("Category", "Unit")]
public class BotHealthServiceTests
{
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 10, 29, 12, 0, 0, TimeSpan.Zero));
    private readonly BotHealthService _sut;

    public BotHealthServiceTests()
    {
        _sut = new BotHealthService(_time);
    }

    [Theory]
    [InlineData(0, ChannelUnavailableReason.NotReportedYet)]
    [InlineData(120, ChannelUnavailableReason.NotReportedYet)]
    [InlineData(121, ChannelUnavailableReason.HeartbeatStale)]
    public void GetChannelStatuses_NoHeartbeatReceived_NoPlatformCountsAsNotConfigured(
        int secondsSinceStart, ChannelUnavailableReason expected)
    {
        _time.Advance(TimeSpan.FromSeconds(secondsSinceStart));

        var bot = _sut.GetChannelStatuses().Where(s => ChannelDestinations.PlatformOf(s.ChannelType) is not null).ToList();

        bot.Should().NotBeEmpty().And.OnlyContain(s => s.Status == ChannelStatus.Degraded && s.Reason == expected);
    }

    [Fact]
    public void GetChannelStatuses_AfterAHeartbeatWithNoPlatforms_EveryPlatformCountsAsNotConfigured()
    {
        _sut.Record([]);

        _sut.GetChannelStatuses().Where(s => ChannelDestinations.PlatformOf(s.ChannelType) is not null)
            .Should().NotBeEmpty().And.OnlyContain(s =>
                s.Status == ChannelStatus.Unavailable && s.Reason == ChannelUnavailableReason.AdapterNotConfigured);
    }

    [Fact]
    public void A_stopped_bot_hides_neither_a_platform_it_did_not_run_nor_a_relay_that_is_down()
    {
        _sut.Record(["discord", "telegram"]);
        _time.Advance(TimeSpan.FromMinutes(3));

        var statuses = _sut.GetChannelStatuses(Health(RelayHold.NotReachable, "discord"));

        ChannelUnavailableReason? ReasonOf(ChannelType type) => statuses.First(s => s.ChannelType == type).Reason;
        ReasonOf(ChannelType.SlackDm).Should().Be(ChannelUnavailableReason.AdapterNotConfigured);
        ReasonOf(ChannelType.DiscordDm).Should().Be(ChannelUnavailableReason.RelayUnavailable);
        ReasonOf(ChannelType.TelegramDm).Should().Be(ChannelUnavailableReason.HeartbeatStale);
    }

    [Fact]
    public void A_relayed_channel_names_the_relay_before_the_bot_has_reported()
    {
        var statuses = _sut.GetChannelStatuses(Health(RelayHold.NotReachable, "discord"));

        statuses.First(s => s.ChannelType == ChannelType.DiscordDm).Reason
            .Should().Be(ChannelUnavailableReason.RelayUnavailable);
        statuses.First(s => s.ChannelType == ChannelType.SlackDm).Reason
            .Should().Be(ChannelUnavailableReason.NotReportedYet);
    }

    [Fact]
    public void GetChannelStatuses_ServesTheLowercaseWireValuesTheClientLists()
    {
        JsonElement Discord() => JsonSerializer.SerializeToElement(
            _sut.GetChannelStatuses().First(s => s.ChannelType == ChannelType.DiscordDm));

        Discord().GetProperty("Status").GetString().Should().Be("degraded");
        Discord().GetProperty("Reason").GetString().Should().Be("not_reported_yet");

        _sut.Record([]);

        Discord().GetProperty("Status").GetString().Should().Be("unavailable");
        Discord().GetProperty("Reason").GetString().Should().Be("adapter_not_configured");
    }

    [Fact]
    public void GetChannelStatuses_NoHeartbeatReceived_WebPushAlwaysAvailable()
    {
        var statuses = _sut.GetChannelStatuses();
        var webPush = statuses.First(s => s.ChannelType == ChannelType.WebPush);
        webPush.Status.Should().Be(ChannelStatus.Available);
        webPush.Reason.Should().BeNull();
    }

    [Fact]
    public void GetChannelStatuses_NoHeartbeatReceived_WebhookAlwaysAvailable()
    {
        var statuses = _sut.GetChannelStatuses();
        var webhook = statuses.First(s => s.ChannelType == ChannelType.Webhook);
        webhook.Status.Should().Be(ChannelStatus.Available);
        webhook.Reason.Should().BeNull();
    }

    [Fact]
    public void GetChannelStatuses_AfterHeartbeat_ReportedPlatformsAreAvailable()
    {
        _sut.Record(["discord", "telegram"]);
        var statuses = _sut.GetChannelStatuses();
        statuses.First(s => s.ChannelType == ChannelType.DiscordDm).Status.Should().Be(ChannelStatus.Available);
        statuses.First(s => s.ChannelType == ChannelType.TelegramGroup).Status.Should().Be(ChannelStatus.Available);
    }

    [Fact]
    public void GetChannelStatuses_AfterHeartbeat_EveryChannelOnAPlatformIsReported()
    {
        _sut.Record(["slack"]);
        var statuses = _sut.GetChannelStatuses();
        statuses.First(s => s.ChannelType == ChannelType.SlackDm).Status.Should().Be(ChannelStatus.Available);
        statuses.First(s => s.ChannelType == ChannelType.SlackChannel).Status.Should().Be(ChannelStatus.Available);
    }

    [Fact]
    public void GetChannelStatuses_CarriesTheDestinationRulesForTheEditor()
    {
        var statuses = _sut.GetChannelStatuses();

        var slackChannel = statuses.First(s => s.ChannelType == ChannelType.SlackChannel);
        slackChannel.Offered.Should().BeTrue();
        slackChannel.RequiresDestination.Should().BeTrue();

        var slackDm = statuses.First(s => s.ChannelType == ChannelType.SlackDm);
        slackDm.Offered.Should().BeTrue();
        slackDm.RequiresDestination.Should().BeFalse();
        slackDm.RequiresLink.Should().BeTrue();

        var whatsAppDm = statuses.First(s => s.ChannelType == ChannelType.WhatsAppDm);
        whatsAppDm.Offered.Should().BeTrue();
        whatsAppDm.RequiresDestination.Should().BeFalse();
        whatsAppDm.RequiresLink.Should().BeTrue();

        statuses.First(s => s.ChannelType == ChannelType.Telegram).Offered.Should().BeFalse();
        statuses.First(s => s.ChannelType == ChannelType.WhatsApp).Offered.Should().BeFalse();
        statuses.First(s => s.ChannelType == ChannelType.WebPush).Offered.Should().BeFalse();
        var inApp = statuses.First(s => s.ChannelType == ChannelType.InApp);
        inApp.Offered.Should().BeTrue();
        inApp.RequiresDestination.Should().BeFalse("it goes to the member, whose id the editor fills in");
    }

    [Fact]
    public void GetChannelStatuses_AfterHeartbeat_TheWhatsAppDmIsAvailableWhenTheBotReportsWhatsApp()
    {
        _sut.Record(["whatsapp"]);
        var statuses = _sut.GetChannelStatuses();
        statuses.First(s => s.ChannelType == ChannelType.WhatsAppDm).Status.Should().Be(ChannelStatus.Available);
    }

    [Fact]
    public void GetChannelStatuses_AfterHeartbeat_UnreportedPlatformsAreUnavailable()
    {
        _sut.Record(["discord"]);
        var statuses = _sut.GetChannelStatuses();
        statuses.First(s => s.ChannelType == ChannelType.SlackDm).Status.Should().Be(ChannelStatus.Unavailable);
    }

    [Fact]
    public void GetChannelStatuses_StaleHeartbeat_ReportedPlatformsAreDegraded()
    {
        _sut.Record(["discord"]);
        _time.Advance(TimeSpan.FromMinutes(3));
        var statuses = _sut.GetChannelStatuses();
        var discord = statuses.First(s => s.ChannelType == ChannelType.DiscordDm);
        discord.Status.Should().Be(ChannelStatus.Degraded);
        discord.Reason.Should().Be(ChannelUnavailableReason.HeartbeatStale);
    }

    [Theory]
    [InlineData(119, ChannelStatus.Available)]
    [InlineData(120, ChannelStatus.Available)]
    [InlineData(121, ChannelStatus.Degraded)]
    public void GetChannelStatuses_HeartbeatTurnsStaleOnlyPastTwoMinutes(int seconds, ChannelStatus expected)
    {
        _sut.Record(["discord"]);
        _time.Advance(TimeSpan.FromSeconds(seconds));

        _sut.GetChannelStatuses().First(s => s.ChannelType == ChannelType.DiscordDm)
            .Status.Should().Be(expected);
    }

    [Fact]
    public void GetChannelStatuses_ANewHeartbeatClearsStaleness()
    {
        _sut.Record(["discord"]);
        _time.Advance(TimeSpan.FromMinutes(5));
        _sut.Record(["discord"]);
        _time.Advance(TimeSpan.FromSeconds(30));

        _sut.GetChannelStatuses().First(s => s.ChannelType == ChannelType.DiscordDm)
            .Status.Should().Be(ChannelStatus.Available);
    }

    [Fact]
    public void GetChannelStatuses_ReturnsAllChannelTypes()
    {
        var statuses = _sut.GetChannelStatuses();
        statuses.Should().HaveCount(Enum.GetValues<ChannelType>().Length);
    }

    [Fact]
    public void GetChannelStatuses_BotChannelsRequireLink()
    {
        _sut.Record(["discord"]);
        var statuses = _sut.GetChannelStatuses();
        statuses.First(s => s.ChannelType == ChannelType.DiscordDm).RequiresLink.Should().BeTrue();
        statuses.First(s => s.ChannelType == ChannelType.WebPush).RequiresLink.Should().BeFalse();
    }

    private static RelayHealth Health(RelayHold hold, params string[] relayPlatforms) =>
        new(hold == RelayHold.None ? RelayHealthState.Up : RelayHealthState.Down, hold, null,
            new Dictionary<string, RelayTransportStatus>())
        {
            RelayPlatforms = relayPlatforms.ToHashSet(),
        };

    [Fact]
    public void A_platform_the_relay_carries_is_named_so()
    {
        _sut.Record(["discord", "slack"]);

        var statuses = _sut.GetChannelStatuses(Health(RelayHold.None, "discord"));

        statuses.First(s => s.ChannelType == ChannelType.DiscordChannel).ViaRelay.Should().BeTrue();
        statuses.First(s => s.ChannelType == ChannelType.DiscordDm).ViaRelay.Should().BeTrue();
        statuses.First(s => s.ChannelType == ChannelType.SlackChannel).ViaRelay.Should().BeFalse();
    }

    [Fact]
    public void A_relayed_channel_is_unavailable_while_the_relay_does_not_deliver()
    {
        _sut.Record(["discord", "slack"]);

        var statuses = _sut.GetChannelStatuses(Health(RelayHold.NotReachable, "discord"));

        var discord = statuses.First(s => s.ChannelType == ChannelType.DiscordChannel);
        discord.Status.Should().Be(ChannelStatus.Unavailable);
        discord.Reason.Should().Be(ChannelUnavailableReason.RelayUnavailable);
        statuses.First(s => s.ChannelType == ChannelType.SlackChannel).Status.Should().Be(ChannelStatus.Available);
    }

    [Fact]
    public void A_relayed_channel_is_unavailable_while_the_relay_reports_its_platform_failing()
    {
        _sut.Record(["discord", "telegram"]);
        var health = Health(RelayHold.None, "discord", "telegram") with
        {
            Transports = new Dictionary<string, RelayTransportStatus>
            {
                ["discord"] = new() { Name = "discord", Ok = false, Reason = "rate_limited" },
                ["telegram"] = new() { Name = "telegram", Ok = true },
            },
        };

        var statuses = _sut.GetChannelStatuses(health);

        statuses.First(s => s.ChannelType == ChannelType.DiscordDm).Status.Should().Be(ChannelStatus.Unavailable);
        statuses.First(s => s.ChannelType == ChannelType.TelegramDm).Status.Should().Be(ChannelStatus.Available);
    }
}
