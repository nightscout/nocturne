using Nocturne.API.Services.Monitoring;
using Nocturne.Core.Models.Alerts;

namespace Nocturne.API.Tests.Services.Monitoring;

public class TrackerAlertRuleSyncSeverityTests
{
    [Theory]
    [InlineData(AlertRuleSeverity.Critical)]
    [InlineData(AlertRuleSeverity.Warning)]
    [InlineData(AlertRuleSeverity.Info)]
    [Trait("Category", "Unit")]
    public void TheReverseMapReturnsTheSeverityTheForwardMapStarted(AlertRuleSeverity severity)
    {
        TrackerAlertRuleSyncService.MapSeverity(severity.ToUrgency()).Should().Be(severity);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void HazardFoldsIntoWarning()
    {
        TrackerAlertRuleSyncService.MapSeverity(NotificationUrgency.Hazard).Should().Be(AlertRuleSeverity.Warning);
    }
}
