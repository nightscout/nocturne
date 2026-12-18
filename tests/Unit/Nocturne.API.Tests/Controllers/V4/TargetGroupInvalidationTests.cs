using FluentAssertions;
using Nocturne.API.Controllers.V4.Analytics;
using Nocturne.API.Controllers.V4.Health;
using Nocturne.API.Tests.Infrastructure;
using Xunit;

namespace Nocturne.API.Tests.Controllers.V4;

/// <summary>
/// The reports read the statistics judged against the target group through the generated remote
/// queries, so a group change has to name those queries or a report open in another tab keeps the
/// old group's figures until its range changes.
/// </summary>
[Trait("Category", "Unit")]
public class TargetGroupInvalidationTests
{
    private static string StatisticsQuery(string action) => $"Statistics_{action}";

    [Theory]
    [InlineData(nameof(StatisticsController.GetRangeAnalytics))]
    [InlineData(nameof(StatisticsController.GetPeriodComparison))]
    [InlineData(nameof(StatisticsController.GetMultiPeriodStatistics))]
    public void SettingTheGroup_RefreshesTheStatisticsJudgedAgainstIt(string read)
    {
        RemoteAttributes.Command<PatientRecordController>(nameof(PatientRecordController.SetTargetGroup))
            .Invalidates.Should().Contain(StatisticsQuery(read));
    }

    [Fact]
    public void SettingTheGroup_RefreshesTheGroupRead()
    {
        RemoteAttributes.Command<PatientRecordController>(nameof(PatientRecordController.SetTargetGroup))
            .Invalidates.Should().Contain(nameof(PatientRecordController.GetTargetGroup));
    }
}
