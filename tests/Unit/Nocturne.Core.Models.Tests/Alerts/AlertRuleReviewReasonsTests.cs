using FluentAssertions;
using Nocturne.Core.Models.Alerts;
using Xunit;

namespace Nocturne.Core.Models.Tests.Alerts;

[Trait("Category", "Unit")]
public class AlertRuleReviewReasonsTests
{
    private const string Threshold = AlertRuleReviewReasons.LegacyThresholdImplausible;
    private const string Type = AlertRuleReviewReasons.ConditionTypeUnrecognized;
    private const string Severity = AlertRuleReviewReasons.SeverityUnrecognized;

    [Theory]
    [InlineData(new[] { Type, Severity }, new[] { Type, Severity })]
    [InlineData(new[] { Type, Type, Type }, new[] { Type })]
    [InlineData(new[] { Threshold, Type, Severity }, new[] { Threshold, Severity })]
    public void Each_reason_is_stored_once_and_three_leave_out_the_type_so_that_they_fit(string[] reasons, string[] kept)
    {
        var stored = AlertRuleReviewReasons.Stored(reasons)!;

        stored.Length.Should().BeLessThanOrEqualTo(AlertRuleReviewReasons.MaxStoredLength);
        AlertRuleReviewReasons.Read(stored).Should().Equal(kept);
    }
}
