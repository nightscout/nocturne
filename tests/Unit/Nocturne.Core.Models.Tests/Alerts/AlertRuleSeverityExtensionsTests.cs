using FluentAssertions;
using Nocturne.Core.Models.Alerts;
using Xunit;

namespace Nocturne.Core.Models.Tests.Alerts;

public class AlertRuleSeverityExtensionsTests
{
    private static readonly Dictionary<AlertRuleSeverity, NotificationUrgency> Expected = new()
    {
        [AlertRuleSeverity.Critical] = NotificationUrgency.Urgent,
        [AlertRuleSeverity.Warning] = NotificationUrgency.Warn,
        [AlertRuleSeverity.Info] = NotificationUrgency.Info,
    };

    [Fact]
    public void EverySeverityIsNamedHere()
    {
        Expected.Keys.Should().BeEquivalentTo(Enum.GetValues<AlertRuleSeverity>());
    }

    [Theory]
    [InlineData(AlertRuleSeverity.Critical, NotificationUrgency.Urgent)]
    [InlineData(AlertRuleSeverity.Warning, NotificationUrgency.Warn)]
    [InlineData(AlertRuleSeverity.Info, NotificationUrgency.Info)]
    public void EachSeverityReadsAsItsUrgency(AlertRuleSeverity severity, NotificationUrgency urgency)
    {
        severity.ToUrgency().Should().Be(urgency);
    }

    [Fact]
    public void AnUnnamedSeverityReadsAsAWarning()
    {
        ((AlertRuleSeverity)int.MaxValue).ToUrgency().Should().Be(NotificationUrgency.Warn);
    }
}
