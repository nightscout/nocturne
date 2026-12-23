using Nocturne.Core.Models.Alerts;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.Infrastructure.Data.Tests.Repositories;

[Trait("Category", "Unit")]
public class AlertRuleChannelRecipientTests
{
    /// <summary>The save cannot name the member once their chat link is gone, so the stored one is what stops the channel.</summary>
    [Theory]
    [InlineData(ChannelType.WhatsAppDm, "+15550001111")]
    [InlineData(ChannelType.DiscordDm, "123456789012345678")]
    public async Task A_rule_saved_again_keeps_the_member_a_direct_message_goes_to(ChannelType type, string account)
    {
        var contexts = TestDbContextFactory.ForInMemoryDatabase($"channel_recipient_{Guid.NewGuid()}", Guid.CreateVersion7());
        var rules = new AlertRuleRepository(contexts, TimeProvider.System);
        var member = Guid.CreateVersion7();
        var id = await rules.CreateAsync(
            new NewAlertRule(
                new AlertRuleWrite(
                    "Low", null, AlertConditionType.Threshold, """{"schema_version":2,"operator":"<","value":70}""",
                    RuleScopeClass.Low, AlertRuleSeverity.Warning, IsEnabled: true, SortOrder: 0, AllowThroughDnd: false,
                    AutoResolveEnabled: false, AutoResolveParams: null, ClientConfiguration: "{}"),
                [new AlertRuleChannelWrite(type, account, null, null, RecipientSubjectId: member)]),
            CancellationToken.None);

        await rules.ReplaceChannelsAsync(
            id, [new AlertRuleChannelWrite(type, account, null, null, RecipientSubjectId: null)], null, CancellationToken.None);

        await using var db = await contexts.CreateAsync(CancellationToken.None);
        (await db.AlertRuleChannels.SingleAsync()).RecipientSubjectId.Should().Be(member);
    }
}
