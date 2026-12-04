using FluentAssertions;
using Nocturne.Core.Models.V4;
using Xunit;

namespace Nocturne.Core.Models.Tests.V4;

[Trait("Category", "Unit")]
public class ActivityRoutingTests
{
    [Fact]
    public void Classify_AnActivityWithABpm_IsAHeartRate()
    {
        var activity = new Activity { Type = "sleep", AdditionalProperties = new Dictionary<string, object> { ["bpm"] = 60 } };

        ActivityRouting.Classify(activity).Should().Be(ActivityDestination.HeartRate, "a reading outranks its type");
    }

    [Theory]
    [InlineData("metric", "steps-total")]
    [InlineData("steps", "steps-total")]
    [InlineData("steps", "STEPS-TOTAL")]
    [InlineData("metric", "walking")]
    public void Classify_AStepActivity_IsAStepCount(string property, string type)
    {
        var activity = new Activity { Type = type, AdditionalProperties = new Dictionary<string, object> { [property] = 1 } };

        ActivityRouting.Classify(activity).Should().Be(ActivityDestination.StepCount);
    }

    [Fact]
    public void Classify_StepsOnAnyOtherType_IsNotAStepCount()
    {
        var activity = new Activity { Type = "walking", AdditionalProperties = new Dictionary<string, object> { ["steps"] = 1 } };

        ActivityRouting.Classify(activity).Should().Be(ActivityDestination.StateSpan);
    }

    [Theory]
    [InlineData("sleep")]
    [InlineData("NAP")]
    [InlineData("rest")]
    [InlineData("sleeping")]
    public void Classify_ASleepType_IsASleepSession(string type)
    {
        ActivityRouting.Classify(new Activity { Type = type }).Should().Be(ActivityDestination.SleepSession);
    }

    [Theory]
    [InlineData("restaurant")]
    [InlineData("rest day")]
    [InlineData("exercise")]
    [InlineData("")]
    [InlineData(null)]
    public void Classify_AnyOtherType_IsAStateSpan(string? type)
    {
        ActivityRouting.Classify(new Activity { Type = type }).Should().Be(ActivityDestination.StateSpan);
        ActivityRouting.IsSleepType(type).Should().BeFalse();
    }

    [Fact]
    public void KeySleepSession_ReplacesTheIdAndSourceAndNamesTheActivityAsTheOriginalRecord()
    {
        var session = new SleepSession { Id = "0199aaaa-bbbb-7ccc-8ddd-000000000001", Source = SleepSource.Oura, OriginalId = "oura-1" };

        ActivityRouting.KeySleepSession(session, "activity-9");

        session.Id.Should().BeNull();
        session.Source.Should().Be(ActivityRouting.SleepSessionSource);
        session.OriginalId.Should().Be("activity-9");
    }

    [Fact]
    public void SleepActivityId_IsTheSessionIdAndFallsBackToItsOriginalId()
    {
        ActivityRouting.SleepActivityId(new SleepSession { Id = "id", OriginalId = "original" }).Should().Be("id");
        ActivityRouting.SleepActivityId(new SleepSession { OriginalId = "original" }).Should().Be("original");
    }
}
