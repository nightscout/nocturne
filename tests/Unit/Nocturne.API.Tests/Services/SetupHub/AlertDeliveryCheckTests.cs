using FluentAssertions;
using Nocturne.API.Services.SetupHub;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Alerts;
using Xunit;

namespace Nocturne.API.Tests.Services.SetupHub;

[Trait("Category", "Unit")]
public class AlertDeliveryCheckTests
{
    private static AlertRuleChannelSnapshot Channel(ChannelType type, string destination) =>
        new(Guid.NewGuid(), Guid.NewGuid(), type, destination, null, 0);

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

    /// <summary>A confirmed test says nothing about a channel it did not go to, nor about a rule it was sent beside.</summary>
    [Theory]
    [InlineData("a", "a", true)]
    [InlineData("a,b", "b,a", true)]
    [InlineData("a", "a,b", false)]
    [InlineData("a,b", "a", false)]
    [InlineData("a", "b", false)]
    [InlineData("", "", false)]
    public void A_test_vouches_for_a_rule_only_while_it_sends_where_the_test_went(string sent, string now, bool matches)
    {
        static string[] Hooks(string names) => names.Split(',', StringSplitOptions.RemoveEmptyEntries);

        AlertDeliveryCheck.Matches(
                Hooks(sent).Select(d => (ChannelType.Webhook, d)).ToHashSet(),
                Hooks(now).Select(d => Channel(ChannelType.Webhook, d)))
            .Should().Be(matches);
    }

    [Fact]
    public void A_member_added_after_the_test_does_not_undo_it_and_a_removed_one_does()
    {
        var hook = Channel(ChannelType.Webhook, "a");
        var tested = Channel(ChannelType.InApp, "tested");
        var added = Channel(ChannelType.InApp, "added");
        var sent = new HashSet<(ChannelType, string)> { (ChannelType.Webhook, "a"), (ChannelType.InApp, "tested") };

        AlertDeliveryCheck.Matches(sent, [hook, tested, added]).Should().BeTrue();
        AlertDeliveryCheck.Matches(sent, [hook, added]).Should().BeFalse();
    }
}
