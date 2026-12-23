using System.Text.Json;
using FluentAssertions;
using Nocturne.Core.Models.V4;
using Xunit;

namespace Nocturne.Core.Models.Tests;

public class ApsStoredColumnsIobTests
{
    private const long Status = 1_750_000_200_000;
    private const long Minute = 60 * 1000;

    private static string Iso(long mills) => DateTimeOffset.FromUnixTimeMilliseconds(mills).ToString("O");

    private static ApsIobCobPoint PointOf(AidAlgorithm algorithm, string? loopJson = null, string? openApsIob = null) =>
        ApsStoredColumns.IobCobPoint(new ApsSnapshot
        {
            Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(Status).UtcDateTime,
            AidAlgorithm = algorithm,
            LoopJson = loopJson,
            AdditionalProperties = openApsIob is null
                ? null
                : new Dictionary<string, object?>
                {
                    [ApsStoredColumns.OpenApsExtrasKey] = JsonSerializer.Deserialize<JsonElement>($$"""{"iob":{{openApsIob}}}"""),
                },
        });

    private static readonly string OpenApsIob =
        $$"""{"time":"{{Iso(Status - 4 * Minute)}}","timestamp":"{{Iso(Status - 6 * Minute)}}","activity":0.0123}""";

    [Fact]
    public void A_loop_point_reads_its_iob_time_from_the_loop_status_and_no_activity()
    {
        var point = PointOf(AidAlgorithm.Loop, $$$"""{"iob":{"iob":"x","timestamp":"{{{Iso(Status - 3 * Minute)}}}"}}""", OpenApsIob);

        point.IobMills.Should().Be(Status - 3 * Minute);
        point.IobActivity.Should().BeNull();
    }

    [Theory]
    [InlineData("""{"failureReason":"pump did not answer"}""", LoopFailureKind.Reported, "pump did not answer")]
    [InlineData("""{"failureReason":" "}""", LoopFailureKind.Reported, null)]
    [InlineData("""{"failureReason":"x","enacted":{"received":false}}""", LoopFailureKind.Reported, "x")]
    [InlineData("""{"enacted":{"received":false}}""", LoopFailureKind.CommandNotReceived, null)]
    [InlineData("""{"enacted":{"rate":1}}""", LoopFailureKind.CommandNotReceived, null)]
    public void A_loop_status_gives_how_its_cycle_failed_and_the_reason(string loopJson, LoopFailureKind kind, string? reason) =>
        ApsStoredColumns.LoopFailure(loopJson).Should().Be((kind, reason));

    [Theory]
    [InlineData("""{"failureReason":null}""")]
    [InlineData("""{"enacted":{"received":true}}""")]
    [InlineData("""{"enacted":null}""")]
    [InlineData("""{"version":"3.0"}""")]
    [InlineData("not json")]
    [InlineData(null)]
    public void A_loop_status_whose_cycle_did_not_fail_gives_no_failure(string? loopJson) =>
        ApsStoredColumns.LoopFailure(loopJson).Should().BeNull();

    [Theory]
    [InlineData(-40, -40)]
    [InlineData(3, 3)]
    [InlineData(6, 0)]
    public void An_enacted_command_is_dated_by_its_own_time_unless_that_is_too_far_ahead(int commandMinutes, int expectedMinutes)
    {
        var command = $$"""{"timestamp":"{{Iso(Status + commandMinutes * Minute)}}"}""";

        EnactedMills(AidAlgorithm.Trio, enactedJson: command).Should().Be(Status + expectedMinutes * Minute);
        EnactedMills(AidAlgorithm.Loop, loopJson: $$"""{"enacted":{{command}}}""").Should().Be(Status + expectedMinutes * Minute);
    }

    [Theory]
    [InlineData("""{"timestamp":"yesterday"}""")]
    [InlineData("""{"rate":1}""")]
    [InlineData("not json")]
    [InlineData(null)]
    public void An_enacted_command_with_no_readable_time_is_dated_by_the_status(string? command)
    {
        EnactedMills(AidAlgorithm.Trio, enactedJson: command).Should().Be(Status);
        EnactedMills(AidAlgorithm.Loop, loopJson: command).Should().Be(Status);
    }

    private static long EnactedMills(AidAlgorithm algorithm, string? enactedJson = null, string? loopJson = null)
    {
        var status = DateTimeOffset.FromUnixTimeMilliseconds(Status).UtcDateTime;
        return ApsStoredColumns.EnactedMills(
            new ApsSnapshot { Timestamp = status, AidAlgorithm = algorithm, EnactedJson = enactedJson, LoopJson = loopJson },
            DeviceClockSkew.LatestCredible(status));
    }

    [Theory]
    [InlineData("""{"iob":"x"}""")]
    [InlineData("""{"iob":{"timestamp":1718000000000}}""")]
    [InlineData("not json")]
    public void A_loop_point_without_an_iob_timestamp_string_has_no_iob_time(string loopJson)
    {
        PointOf(AidAlgorithm.Loop, loopJson).IobMills.Should().BeNull();
    }

    [Fact]
    public void An_openaps_point_reads_its_iob_time_and_activity_from_the_stored_extras()
    {
        var point = PointOf(AidAlgorithm.Trio, $$$"""{"iob":{"timestamp":"{{{Iso(Status - 1 * Minute)}}}"}}""", OpenApsIob);

        point.IobMills.Should().Be(Status - 4 * Minute);
        point.IobActivity.Should().Be(0.0123);
    }

    [Fact]
    public void An_openaps_iob_time_or_activity_of_another_json_type_is_none()
    {
        var point = PointOf(AidAlgorithm.OpenAps, openApsIob: """{"time":5,"activity":"0.5"}""");

        point.IobMills.Should().BeNull();
        point.IobActivity.Should().BeNull();
    }

    [Theory]
    [InlineData(AidAlgorithm.OpenAps, null, "2025-06-15T15:06:40Z", "2025-06-15T15:06:40Z")]
    [InlineData(AidAlgorithm.OpenAps, "", "2025-06-15T15:06:40Z", "2025-06-15T15:06:40Z")]
    [InlineData(AidAlgorithm.OpenAps, "2025-06-15T15:05:40Z", "2025-06-15T15:06:40Z", "2025-06-15T15:05:40Z")]
    [InlineData(AidAlgorithm.Loop, "2025-06-15T15:05:40Z", null, null)]
    public void The_iob_time_is_the_openaps_time_before_its_timestamp_and_never_read_for_loop(
        AidAlgorithm algorithm, string? time, string? timestamp, string? expected)
    {
        ApsStoredColumns.IobMills(algorithm, null, time, timestamp).Should().Be(
            expected is null ? null : DateTimeOffset.Parse(expected).ToUnixTimeMilliseconds());
    }

    [Theory]
    [InlineData(AidAlgorithm.OpenAps, "0.0123", 0.0123)]
    [InlineData(AidAlgorithm.Loop, "0.0123", null)]
    [InlineData(AidAlgorithm.OpenAps, "1e400", null)]
    public void The_activity_is_the_openaps_number_and_never_read_for_loop(AidAlgorithm algorithm, string text, double? expected)
    {
        ApsStoredColumns.IobActivity(algorithm, text).Should().Be(expected);
    }
}
