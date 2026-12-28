using System.Text.Json;
using FluentAssertions;
using Nocturne.Core.Models;
using Xunit;

namespace Nocturne.Core.Models.Tests;

[Trait("Category", "Unit")]
public class ActivityTimeTests
{
    private static Activity Read(string json) => JsonSerializer.Deserialize<Activity>(json)!;

    [Theory]
    [InlineData("""{"mills":5,"timestamp":4,"timeStamp":3,"created_at":"1970-01-01T00:00:00.002Z"}""", 5)]
    [InlineData("""{"timestamp":4,"timeStamp":3,"created_at":"1970-01-01T00:00:00.002Z"}""", 4)]
    [InlineData("""{"timestamp":0,"timeStamp":3,"created_at":"1970-01-01T00:00:00.002Z"}""", 3)]
    [InlineData("""{"timeStamp":"3","created_at":"1970-01-01T00:00:00.002Z"}""", 3)]
    [InlineData("""{"mills":0,"timeStamp":0,"created_at":"1970-01-01T00:00:00.002"}""", 2)]
    [InlineData("""{"created_at":"Thu Jan 01 1970 01:00:05 GMT+0100 (Central European Standard Time)"}""", 5000)]
    [InlineData("""{"created_at":"1970-01-01T01:00:05+01:00[Europe/Berlin]"}""", 5000)]
    [InlineData("""{"created_at":"yesterday"}""", 0)]
    [InlineData("{}", 0)]
    public void An_activity_is_timed_by_the_first_field_that_holds_a_time(string json, long mills) =>
        ActivityTime.MillsOf(Read(json)).Should().Be(mills);

    [Theory]
    [InlineData("{}", true)]
    [InlineData("""{"created_at":"1970-01-01T00:00:00Z"}""", true)]
    [InlineData("""{"created_at":"1969-12-31T00:00:00Z"}""", true)]
    [InlineData("""{"mills":1}""", false)]
    public void An_activity_dated_after_the_epoch_alone_carries_a_time(string json, bool undated) =>
        ActivityTime.IsUndated(Read(json)).Should().Be(undated);

    [Fact]
    public void The_time_a_client_gave_is_apart_from_when_the_activity_was_created()
    {
        var activity = Read("""{"mills":5,"created_at":"1970-01-01T01:00:00.002+01:00"}""");

        ActivityTime.Client(activity).Should().Be(0);
        ActivityTime.CreatedAt(activity).Should().Be(2);
        ActivityTime.CreatedAt(Read("{}")).Should().BeNull();
    }
}
