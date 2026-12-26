using FluentAssertions;
using Nocturne.Core.Models.Alerts;
using Xunit;

namespace Nocturne.Core.Models.Tests.Alerts;

[Trait("Category", "Unit")]
public class ChatRetryTests
{
    private static readonly DateTime Now = new(2026, 12, 25, 3, 0, 0, DateTimeKind.Utc);

    [Theory]
    [InlineData(ChatSendFailure.Unknown, AlertRuleSeverity.Critical, true)]
    [InlineData(ChatSendFailure.NotSent, AlertRuleSeverity.Critical, true)]
    [InlineData(ChatSendFailure.Refused, AlertRuleSeverity.Critical, false)]
    [InlineData(ChatSendFailure.Unknown, AlertRuleSeverity.Warning, false)]
    [InlineData(ChatSendFailure.NotSent, AlertRuleSeverity.Warning, true)]
    [InlineData(ChatSendFailure.NotSent, AlertRuleSeverity.Info, true)]
    [InlineData(ChatSendFailure.Refused, AlertRuleSeverity.Warning, false)]
    public void Only_a_critical_alert_is_tried_again_when_it_may_have_arrived(
        ChatSendFailure failure, AlertRuleSeverity severity, bool again)
    {
        ChatRetry.NextAt(failure, severity, 1, Now).HasValue.Should().Be(again);
    }

    [Theory]
    [InlineData(1, 30)]
    [InlineData(2, 60)]
    [InlineData(3, 120)]
    [InlineData(4, 240)]
    [InlineData(5, 300)]
    [InlineData(500, 300)]
    public void The_wait_doubles_up_to_five_minutes_and_the_tries_never_end_by_count(int failures, int seconds)
    {
        ChatRetry.NextAt(ChatSendFailure.NotSent, AlertRuleSeverity.Critical, failures, Now)
            .Should().Be(Now.AddSeconds(seconds));
    }
}
