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
    public void EverySeverityReadsAsItsUrgency()
    {
        foreach (var severity in Enum.GetValues<AlertRuleSeverity>())
        {
            Expected.Should().ContainKey(severity);
            severity.ToUrgency().Should().Be(Expected[severity]);
            ((AlertRuleSeverity?)severity).ToUrgency().Should().Be(Expected[severity]);
        }
    }

    [Fact]
    public void AnUnnamedSeverityReadsAsAWarning()
    {
        ((AlertRuleSeverity)int.MaxValue).ToUrgency().Should().Be(NotificationUrgency.Warn);
    }

    [Fact]
    public void AnUnknownSeverityReadsAsAWarning()
    {
        ((AlertRuleSeverity?)null).ToUrgency().Should().Be(NotificationUrgency.Warn);
    }
}
