using FluentAssertions;
using Nocturne.API.Services.SetupHub;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Alerts;
using Xunit;

namespace Nocturne.API.Tests.Services.SetupHub;

[Trait("Category", "Unit")]
public class AlertDeliveryCheckTests
{
    [Theory]
    [InlineData(ChannelType.InApp, false)]
    [InlineData(ChannelType.WebPush, false)]
    [InlineData(ChannelType.DeviceAction, false)]
    [InlineData(ChannelType.Webhook, true)]
    [InlineData(ChannelType.ResendEmail, true)]
    [InlineData(ChannelType.WhatsAppDm, true)]
    public void Only_a_channel_outside_Nocturne_reaches_someone_with_no_page_open(ChannelType type, bool reaches)
    {
        AlertDeliveryCheck.DeliversWhileClosed(type).Should().Be(reaches);
    }
}
