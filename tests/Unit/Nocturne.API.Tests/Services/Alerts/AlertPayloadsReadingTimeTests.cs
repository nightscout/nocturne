using FluentAssertions;
using Nocturne.API.Services.Alerts;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Alerts;
using Xunit;

namespace Nocturne.API.Tests.Services.Alerts;

[Trait("Category", "Unit")]
public class AlertPayloadsReadingTimeTests
{
    private static readonly DateTime Now = new(2026, 11, 29, 3, 0, 0, DateTimeKind.Utc);

    /// <summary>A person who reads the message must be able to tell an old reading from a new one.</summary>
    [Theory]
    [InlineData(-9, -9)]
    [InlineData(null, 0)]
    public void An_alert_gives_the_time_of_its_reading_and_only_without_one_the_time_it_was_made(
        int? readingMinutes, int expectedMinutes)
    {
        var tenant = Guid.CreateVersion7();
        var rule = new AlertRuleSnapshot(
            Guid.CreateVersion7(), tenant, "low", AlertConditionType.Threshold,
            """{"schema_version":2,"operator":"<","value":70}""", AlertRuleSeverity.Warning, "{}", 0,
            AutoResolveEnabled: false, AutoResolveParams: null);
        DateTime? readingAt = readingMinutes is { } minutes ? Now.AddMinutes(minutes) : null;
        var context = new SensorContext
        {
            LatestValue = readingAt is null ? null : 60m, LatestTimestamp = readingAt, TrendRate = null, LastReadingAt = readingAt,
        };

        AlertPayloads.Build(rule, context, tenant, Guid.CreateVersion7(), Guid.CreateVersion7(), tenant: null, 1, Now)
            .ReadingTimestamp.Should().Be(Now.AddMinutes(expectedMinutes));
    }
}
