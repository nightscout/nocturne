using FluentAssertions;
using Nocturne.Core.Models;
using Xunit;

namespace Nocturne.Core.Models.Tests.Trackers;

[Trait("Category", "Unit")]
public class TrackerInstanceTests
{
    private static readonly DateTime Started = new(2026, 12, 1, 8, 0, 0, DateTimeKind.Utc);

    [Theory]
    [InlineData(null, 240)]
    [InlineData(72, 72)]
    public void TheAge_StopsWhenTheRunIsCompleted(int? completedAfterHours, double age)
    {
        var run = new TrackerInstance
        {
            Definition = TrackerDefinition.Restore(Guid.NewGuid(), "Sensor"),
            StartedAt = Started,
            CompletedAt = completedAfterHours is { } hours ? Started.AddHours(hours) : null,
        };

        run.AgeHoursAt(Started.AddHours(240)).Should().Be(age);
    }
}
