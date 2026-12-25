using FluentAssertions;
using Nocturne.Core.Models;
using Nocturne.Infrastructure.Data.Mappers;

namespace Nocturne.Infrastructure.Data.Tests.Mappers;

/// <summary>
/// Where an activity ends: after its duration, or with none sent at its start for an exercise and not at all
/// for a state that goes on until it is ended. An activity read back has the duration it was sent with.
/// </summary>
[Trait("Category", "Unit")]
public class ActivityStateSpanMapperEndTests
{
    private static readonly DateTime Start = new(2026, 6, 15, 8, 0, 0, DateTimeKind.Utc);

    private static StateSpan Stored(string type, double? duration) => ActivityStateSpanMapper.ToStateSpan(new Activity
    {
        Id = "activity-1",
        Type = type,
        Mills = Start.ToMills(),
        Duration = duration,
    });

    [Theory]
    [InlineData(null)]
    [InlineData(0d)]
    public void AnExerciseSentWithNoDuration_EndsAtItsStart_AndIsServedWithNone(double? duration)
    {
        var span = Stored("exercise", duration);

        span.EndTimestamp.Should().Be(Start);
        ActivityStateSpanMapper.ToActivity(span)!.Duration.Should().BeNull();
    }

    [Theory]
    [InlineData("illness", null)]
    [InlineData("illness", 0d)]
    [InlineData("travel", null)]
    public void AnIllnessOrATripSentWithNoDuration_StaysOpen(string type, double? duration)
    {
        Stored(type, duration).EndTimestamp.Should().BeNull();
    }

    [Theory]
    [InlineData("exercise")]
    [InlineData("illness")]
    public void AnActivitySentWithADuration_EndsAfterIt(string type)
    {
        var span = Stored(type, 45);

        span.EndTimestamp.Should().Be(Start.AddMinutes(45));
        ActivityStateSpanMapper.ToActivity(span)!.Duration.Should().Be(45);
    }
}
