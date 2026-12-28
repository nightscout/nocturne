using FluentAssertions;
using Moq;
using Nocturne.API.Services.Alerts;
using Nocturne.API.Tests.Services.Relay;
using Nocturne.Core.Alerts.Native;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Alerts;
using Nocturne.Core.Models.ClientDevices;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;

namespace Nocturne.API.Tests.Services.Alerts;

/// <summary>
/// A channel on Nocturne Relay delivers only while the relay does, and is judged by its destination
/// first; low coverage, the send level and the owner's channel notice read that state.
/// </summary>
[Trait("Category", "Unit")]
public class AlertChannelStatesRelayTests
{
    private static readonly Guid Tenant = Guid.CreateVersion7();
    private static readonly DateTime Now = new(2026, 12, 14, 9, 0, 0, DateTimeKind.Utc);

    private static AlertRuleChannelSnapshot Discord(int fromLevel = 0) =>
        new(Guid.NewGuid(), Guid.Empty, ChannelType.DiscordChannel, "1234567890", null, 0, FromLevel: fromLevel);

    private static AlertRuleChannelSnapshot Webhook(int fromLevel = 0) =>
        new(Guid.NewGuid(), Guid.Empty, ChannelType.Webhook, "https://example.test/hook", null, 0, FromLevel: fromLevel);

    private static AlertRuleChannelSnapshot DiscordDm() =>
        new(Guid.NewGuid(), Guid.Empty, ChannelType.DiscordDm, "123456789012345678", null, 0);

    private static Task<AlertChannelStates> StatesAsync(TestRelayGate relay, params AlertRuleChannelSnapshot[] channels)
    {
        var members = new Mock<ITenantMembershipRepository>();
        members.Setup(m => m.ListLivePeopleAsync(Tenant, Now, It.IsAny<CancellationToken>())).ReturnsAsync([]);
        return AlertChannelStates.LoadAsync(
            channels, Tenant, Now, members.Object,
            new TestNocturneDbContextFactory(TestDbContextFactory.CreateInMemoryContext($"relay_states_{Guid.NewGuid()}")),
            relay, CancellationToken.None);
    }

    [Fact]
    public async Task A_channel_on_the_relay_delivers_while_the_relay_does()
    {
        var discord = Discord();

        var verdict = (await StatesAsync(TestRelayGate.Carrying(ChannelType.DiscordChannel), discord)).Of(discord);

        verdict.IsActive.Should().BeTrue();
        verdict.Relayed.Should().BeTrue();
    }

    [Fact]
    public async Task A_channel_on_the_relay_does_not_deliver_while_the_relay_is_down_and_says_why()
    {
        var relay = TestRelayGate.Carrying(ChannelType.DiscordChannel);
        relay.Health = TestRelayGate.NotReachableSince(new DateTimeOffset(Now.AddMinutes(-5)));
        var discord = Discord();
        var webhook = Webhook();

        var states = await StatesAsync(relay, discord, webhook);

        states.Of(discord).Should().Match<AlertChannelVerdict>(v =>
            v.State == AlertChannelState.RelayUnavailable
            && v.Relayed
            && v.Reason == "Not sent: Nocturne Relay stopped at 2026-12-14 08:55 UTC");
        states.Of(webhook).Should().Match<AlertChannelVerdict>(v => v.IsActive && !v.Relayed);
    }

    [Fact]
    public async Task A_channel_on_the_relay_whose_destination_does_not_deliver_keeps_that_reason()
    {
        var relay = TestRelayGate.Carrying(ChannelType.DiscordDm);
        relay.Health = TestRelayGate.PlanEnded;
        var dm = DiscordDm();

        (await StatesAsync(relay, dm)).Of(dm).State.Should().Be(AlertChannelState.NoRecipient);
    }

    [Fact]
    public async Task The_relay_is_not_read_when_no_channel_judged_is_on_it()
    {
        var relay = TestRelayGate.Carrying(ChannelType.DiscordChannel);

        await StatesAsync(relay, Webhook());

        relay.HealthReads.Should().Be(0);
    }

    [Fact]
    public async Task A_low_rule_whose_only_channel_is_on_a_relay_that_is_down_does_not_cover_lows()
    {
        var relay = TestRelayGate.Carrying(ChannelType.DiscordChannel);
        var discord = Discord();
        var rule = new AlertRuleRecord(
            new AlertRuleSnapshot(
                Guid.NewGuid(), Tenant, "Low", AlertConditionType.Threshold, "{}", AlertRuleSeverity.Critical, "{}", 0,
                false, null, ScopeClass: RuleScopeClass.Low),
            null, true, null, null, [discord]);
        IReadOnlyList<RustValidationIssue> noIssues = [];

        LowCoverage.Covers(rule, noIssues, await StatesAsync(relay, discord), Mock.Of<IRuleScopeClassifier>()).Should().BeTrue();

        relay.Health = TestRelayGate.PlanEnded;
        LowCoverage.Covers(rule, noIssues, await StatesAsync(relay, discord), Mock.Of<IRuleScopeClassifier>()).Should().BeFalse();
    }

    [Fact]
    public async Task An_opening_whose_level_0_channel_is_held_by_the_relay_does_not_go_to_a_higher_level()
    {
        var relay = TestRelayGate.Carrying(ChannelType.DiscordChannel);
        relay.Health = TestRelayGate.PlanEnded;
        IReadOnlyList<AlertRuleChannelSnapshot> channels = [Discord(fromLevel: 0), Webhook(fromLevel: 1)];

        var states = await StatesAsync(relay, [.. channels]);

        AlertSendLevel.SentAt(channels, 0, states).Should().Be(0, "the fallback channels carry the alert at its level");
        AlertSendLevel.OpeningFallsBack(channels, states).Should().BeFalse();
    }

    [Theory]
    [InlineData(DeviceKinds.Tv, 1)]
    [InlineData(DeviceKinds.Companion, 0)]
    public async Task A_tv_at_level_0_does_not_hold_the_opening_back_from_a_channel_at_a_higher_level(string kind, int level)
    {
        IReadOnlyList<AlertRuleChannelSnapshot> channels =
        [
            new(Guid.NewGuid(), Guid.Empty, ChannelType.DeviceAction, kind, null, 0),
            Webhook(fromLevel: 1),
        ];

        AlertSendLevel.SentAt(channels, 0, await StatesAsync(TestRelayGate.Off, [.. channels])).Should().Be(level);
    }
}
