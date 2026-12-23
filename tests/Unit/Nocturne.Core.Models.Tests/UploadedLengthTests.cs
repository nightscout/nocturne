using System.Text.Json;
using FluentAssertions;
using Nocturne.Core.Models;
using Xunit;

namespace Nocturne.Core.Models.Tests;

[Trait("Category", "Unit")]
public class UploadedLengthTests
{
    private static Treatment Read(string json) => JsonSerializer.Deserialize<Treatment>(json)!;

    [Theory]
    [InlineData("""{"duration":4,"durationInMilliseconds":271500}""", 271_500)]
    [InlineData("""{"durationInMilliseconds":271500}""", 271_500)]
    [InlineData("""{"duration":4}""", 240_000)]
    [InlineData("""{"duration":0,"durationInMilliseconds":30000}""", 30_000)]
    [InlineData("""{"duration":10,"durationInMilliseconds":1800000}""", 600_000)]
    [InlineData("""{"duration":5,"durationInMilliseconds":240000}""", 300_000)]
    [InlineData("""{"duration":0,"durationInMilliseconds":1800000}""", 0)]
    [InlineData("""{"duration":-5}""", 0)]
    [InlineData("""{"durationInMilliseconds":-5}""", 0)]
    [InlineData("""{}""", 0)]
    public void The_length_is_the_exact_one_unless_the_minutes_say_another(string json, long expected) =>
        Read(json).LengthInMilliseconds.Should().Be(expected);

    [Fact]
    public void Carbs_a_connector_copied_keep_their_length_in_whole_minutes()
    {
        var copied = Read("""{"carbs":30,"duration":90.4}""");
        copied.DisownDuration();

        var served = new Treatment();
        UploadedLength.RestoreOfCarbs(served, UploadedLength.KeepOfCarbs(null, copied));

        served.DurationOnWire.Should().Be(90);
    }

    [Fact]
    public void Carbs_beside_insulin_leave_the_length_to_the_bolus() =>
        UploadedLength.KeepOfCarbs(null, Read("""{"insulin":2,"carbs":30,"duration":90}""")).Should().BeNull();

    [Fact]
    public void Carbs_eaten_at_once_keep_no_length() =>
        UploadedLength.KeepOfCarbs(null, Read("""{"carbs":30,"duration":0,"durationInMilliseconds":0}""")).Should().BeNull();
}
