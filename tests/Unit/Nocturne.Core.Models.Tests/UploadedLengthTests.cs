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
    [InlineData("""{"duration":10,"durationInMilliseconds":1800000}""", 1_800_000)]
    [InlineData("""{"duration":5,"durationInMilliseconds":0}""", 300_000)]
    [InlineData("""{"duration":-5}""", 0)]
    [InlineData("""{"durationInMilliseconds":-5}""", 0)]
    [InlineData("""{}""", 0)]
    public void The_milliseconds_count_before_the_minutes(string json, long expected) =>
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

    /// <summary>A record without a length is served 0, which a client sends back; one with a length lost it on purpose.</summary>
    [Theory]
    [InlineData(null, 0d, null)]
    [InlineData(null, 20d, 20d)]
    [InlineData(null, null, null)]
    [InlineData(30d, 0d, 0d)]
    [InlineData(30d, null, 0d)]
    [InlineData(30d, 20d, 20d)]
    public void AWriteOverARecord_SettlesTheLengthItLeavesOutOrSendsBackAsServed(double? stored, double? sent, double? kept)
    {
        static Dictionary<string, object?> Of(double? minutes) => minutes is null ? [] : new() { ["duration"] = minutes };

        var record = UploadedLength.SettleOver(Of(sent), Of(stored));

        KeptField.Double(record, "duration").Should().Be(kept);
        UploadedLength.IsKept(record).Should().Be(kept is not null);
    }
}
