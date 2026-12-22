using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.Connectors.Glooko.Mappers;
using Nocturne.Connectors.Glooko.Models;
using Nocturne.Core.Models.V4;
using Nocturne.Tests.Shared.Connectors;
using Xunit;

namespace Nocturne.Connectors.Glooko.Tests.Mappers;

/// <summary>A basal rate Glooko does not give, or gives in a form that cannot be read, is unknown and not 0 U/h.</summary>
public class GlookoTempBasalUnknownRateTests
{
    private static readonly DateTime Start = new(2026, 12, 3, 10, 0, 0, DateTimeKind.Utc);

    private static GlookoTempBasals Map(params (string Feed, string Record)[] records)
    {
        var mapper = new GlookoTempBasalMapper("glooko-connector", OneZoneGlookoTime.In("UTC"), NullLogger.Instance);
        var feeds = string.Join(",", records.GroupBy(r => r.Feed)
            .Select(feed => $"\"{feed.Key}\":[{string.Join(",", feed.Select(r => r.Record))}]"));
        return records[0].Feed.EndsWith('s')
            ? mapper.TransformV2ToTempBasals(JsonSerializer.Deserialize<GlookoBatchData>($"{{{feeds}}}")!)
            : mapper.TransformV3ToTempBasals(
                JsonSerializer.Deserialize<GlookoV3GraphResponse>($"{{\"series\":{{{feeds}}}}}")!);
    }

    /// <summary>A record of <paramref name="feed"/>, in the V2 shape for a V2 feed and the V3 shape for a V3 series.</summary>
    private static (string Feed, string Record) At(string feed, int minutes, string? rate, int? duration)
    {
        var at = Start.AddMinutes(minutes);
        var isV2 = feed.EndsWith('s');
        List<string> fields =
        [
            isV2 ? $"\"timestamp\":\"{at:s}Z\"" : $"\"x\":{new DateTimeOffset(at).ToUnixTimeSeconds()}",
        ];
        if (rate is not null)
            fields.Add($"\"{(isV2 ? "rate" : "y")}\":{rate}");
        if (duration is not null)
            fields.Add($"\"duration\":{duration}");
        return (feed, $"{{{string.Join(",", fields)}}}");
    }

    public static TheoryData<string, TempBasalOrigin> Feeds => new()
    {
        { "temporaryBasal", TempBasalOrigin.Manual },
        { "scheduledBasal", TempBasalOrigin.Scheduled },
        { "temporaryBasals", TempBasalOrigin.Manual },
        { "scheduledBasals", TempBasalOrigin.Scheduled },
    };

    [Theory]
    [MemberData(nameof(Feeds))]
    public void A_record_with_a_duration_and_no_rate_is_unknown_for_its_length(string feed, TempBasalOrigin origin)
    {
        var span = Map(At(feed, 0, rate: null, duration: 3600)).Spans.Should().ContainSingle().Subject;

        span.Rate.Should().BeNull();
        span.StartTimestamp.Should().Be(Start);
        span.EndTimestamp.Should().Be(Start.AddHours(1));
        span.Origin.Should().Be(origin);
    }

    [Theory]
    [MemberData(nameof(Feeds))]
    public void A_rate_that_cannot_be_read_is_unknown_and_one_that_can_is_kept(string feed, TempBasalOrigin origin)
    {
        string[] rates = ["null", "\"\"", "\"0,8\"", "\"NaN\"", "-1", "0", "\"0.8\"", "0.8"];

        var mapped = Map([.. rates.Select((rate, i) => At(feed, i * 60, rate, 3600))]);

        mapped.Spans.Select(span => span.Rate).Should().Equal(null, null, null, null, null, 0, 0.8, 0.8);
        mapped.Spans.Should().OnlyContain(span => span.Origin == origin);
        mapped.SkippedRecords.Should().Be(0);
    }

    [Theory]
    [MemberData(nameof(Feeds))]
    public void A_record_with_no_rate_and_no_duration_is_unknown_with_no_end_where_nothing_known_runs(
        string feed, TempBasalOrigin origin)
    {
        var mapped = Map(
            At(feed, 0, "1", 3600), At(feed, 60, rate: null, duration: null), At(feed, 120, "1", 3600));

        mapped.Spans.Should().HaveCount(3);
        mapped.Spans[1].Rate.Should().BeNull();
        mapped.Spans[1].EndTimestamp.Should().BeNull();
        mapped.Spans[1].Origin.Should().Be(origin);
        mapped.SkippedRecords.Should().Be(0);
    }

    [Theory]
    [InlineData("temporaryBasal", "scheduledBasal", 0)]
    [InlineData("temporaryBasal", "scheduledBasal", 30)]
    [InlineData("scheduledBasal", "suspendBasal", 0)]
    [InlineData("temporaryBasals", "scheduledBasals", 0)]
    [InlineData("temporaryBasals", "scheduledBasals", 30)]
    [InlineData("scheduledBasals", "suspendBasals", 0)]
    public void A_record_with_no_rate_and_no_duration_does_not_hide_a_known_one(
        string feed, string knownFeed, int minutesIn)
    {
        var mapped = Map(At(feed, minutesIn, rate: null, duration: null), At(knownFeed, 0, "0", 3600));

        mapped.Spans.Should().ContainSingle().Which.Rate.Should().Be(0);
        mapped.SkippedRecords.Should().Be(1, "the batch then deletes no stored span");
    }
}
