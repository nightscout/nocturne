using FluentAssertions;
using Nocturne.Core.Models.Alerts;
using Xunit;

namespace Nocturne.Core.Models.Tests.Alerts;

[Trait("Category", "Unit")]
public class ChannelDestinationsTests
{
    /// <summary>
    /// The chat links store these names and the bot reports them. Another name finds no link, and takes a
    /// channel on Nocturne Relay for one that is not, so its alerts never fall back.
    /// </summary>
    [Theory]
    [InlineData(ChannelType.DiscordDm, "discord")]
    [InlineData(ChannelType.DiscordChannel, "discord")]
    [InlineData(ChannelType.SlackDm, "slack")]
    [InlineData(ChannelType.SlackChannel, "slack")]
    [InlineData(ChannelType.TelegramDm, "telegram")]
    [InlineData(ChannelType.TelegramGroup, "telegram")]
    [InlineData(ChannelType.WhatsAppDm, "whatsapp")]
    [InlineData(ChannelType.ResendEmail, "resend")]
    [InlineData(ChannelType.InApp, null)]
    [InlineData(ChannelType.Webhook, null)]
    public void A_channel_goes_through_the_platform_the_bot_names(ChannelType type, string? platform)
    {
        ChannelDestinations.PlatformOf(type).Should().Be(platform);
    }
}
