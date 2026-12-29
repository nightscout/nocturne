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

    private static bool IsV2(string feed) => feed.EndsWith("Basals", StringComparison.Ordinal);

    private static GlookoTempBasals Map(params (string Feed, string Record)[] records)
    {
        var mapper = new GlookoTempBasalMapper("glooko-connector", OneZoneGlookoTime.In("UTC"), NullLogger.Instance);
        var feeds = string.Join(",", records.GroupBy(r => r.Feed)
            .Select(feed => $"\"{feed.Key}\":[{string.Join(",", feed.Select(r => r.Record))}]"));
        return IsV2(records[0].Feed)
            ? mapper.TransformV2ToTempBasals(JsonSerializer.Deserialize<GlookoBatchData>($"{{{feeds}}}")!)
            : mapper.TransformV3ToTempBasals(
                JsonSerializer.Deserialize<GlookoV3GraphResponse>($"{{\"series\":{{{feeds}}}}}")!);
    }

    /// <summary>A record of <paramref name="feed"/>, in the V2 shape for a V2 feed and the V3 shape for a V3 series.</summary>
    private static (string Feed, string Record) At(string feed, int minutes, string? rate, int? duration)
    {
        var at = Start.AddMinutes(minutes);
        var isV2 = IsV2(feed);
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
    [InlineData("temporaryBasal")]
    [InlineData("scheduledBasal")]
    [InlineData("suspendBasal")]
    [InlineData("lgsPlgs")]
    [InlineData("temporaryBasals")]
    [InlineData("scheduledBasals")]
    [InlineData("suspendBasals")]
    public void A_record_of_one_second_has_an_end(string feed) =>
        Map(At(feed, 0, rate: "1", duration: 1)).Spans.Should().ContainSingle()
            .Which.EndTimestamp.Should().Be(Start.AddSeconds(1));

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
    [InlineData("temporaryBasal", "scheduledBasal")]
    [InlineData("scheduledBasal", "suspendBasal")]
    [InlineData("scheduledBasal", "lgsPlgs")]
    [InlineData("temporaryBasals", "scheduledBasals")]
    [InlineData("scheduledBasals", "suspendBasals")]
    public void A_record_with_no_rate_and_no_duration_is_left_out_where_a_known_one_starts(string feed, string knownFeed)
    {
        var unknownId = Map(At(feed, 0, rate: null, duration: null)).Spans.Should().ContainSingle().Subject.LegacyId;

        var mapped = Map(At(feed, 0, rate: null, duration: null), At(knownFeed, 0, "0", 3600));

        mapped.Spans.Should().ContainSingle().Which.Rate.Should().Be(0);
        mapped.LeftOutIds.Should().Equal(unknownId!);
        mapped.SkippedRecords.Should().Be(0, "the record was read, so the batch is still complete");
    }

    [Theory]
    [InlineData("temporaryBasal", "scheduledBasal", 3600)]
    [InlineData("temporaryBasal", "scheduledBasal", null)]
    [InlineData("temporaryBasals", "scheduledBasals", 3600)]
    [InlineData("temporaryBasals", "scheduledBasals", null)]
    public void A_record_with_no_rate_and_no_duration_that_starts_after_a_known_one_is_unknown(
        string feed, string knownFeed, int? knownDuration)
    {
        var mapped = Map(At(feed, 30, rate: null, duration: null), At(knownFeed, 0, "1", knownDuration));

        mapped.Spans.Should().HaveCount(2);
        var unknown = mapped.Spans.Should().ContainSingle(span => span.Rate == null).Subject;
        unknown.StartTimestamp.Should().Be(Start.AddMinutes(30));
        unknown.EndTimestamp.Should().BeNull();
        mapped.LeftOutIds.Should().BeEmpty();
    }

    [Theory]
    [InlineData("temporaryBasal", "scheduledBasal")]
    [InlineData("temporaryBasals", "scheduledBasals")]
    public void Two_records_with_no_rate_at_one_start_are_both_unknown(string feed, string otherFeed)
    {
        var mapped = Map(
            At(feed, 0, rate: null, duration: null), At(otherFeed, 0, rate: null, duration: null));

        mapped.Spans.Should().HaveCount(2).And.OnlyContain(span => span.Rate == null && span.EndTimestamp == null);
        mapped.LeftOutIds.Should().BeEmpty();
    }

    [Theory]
    [MemberData(nameof(Feeds))]
    public void A_record_counts_as_read_once_its_rate_is_known_or_another_covers_its_start(string feed, TempBasalOrigin _)
    {
        var unknown = Map(At(feed, 0, rate: "\"0,8\"", duration: null)).Records.Should().ContainSingle().Subject;
        (unknown.IsUnread, unknown.At).Should().Be((true, Start));
        unknown.Key.Should().NotContain("0,8");

        Map(At(feed, 0, rate: "0", duration: null)).Records.Should().ContainSingle()
            .Which.Should().Be(unknown with { IsUnread = false });
        var covered = Map(At(feed, 0, rate: null, duration: null), At(IsV2(feed) ? "suspendBasals" : "suspendBasal", 0, null, 3600));
        covered.Records.Should().HaveCount(2).And.OnlyContain(record => !record.IsUnread);
        covered.Records.Should().Contain(record => record.Key == unknown.Key);
    }

    [Theory]
    [InlineData("null", false)]
    [InlineData("\"\"", false)]
    [InlineData("\"0,8\"", true)]
    [InlineData("\"NaN\"", true)]
    [InlineData("-1", true)]
    [InlineData("[]", true)]
    public void Only_a_rate_that_was_sent_is_unread(string rate, bool isUnread)
    {
        foreach (var feed in new[] { "temporaryBasal", "scheduledBasal", "temporaryBasals", "scheduledBasals" })
        {
            var mapped = Map(At(feed, 0, rate, 3600));

            mapped.Spans.Should().ContainSingle().Which.Rate.Should().BeNull();
            mapped.Records.Should().ContainSingle().Which.IsUnread.Should().Be(isUnread, feed);
        }
    }

    [Theory]
    [MemberData(nameof(Feeds))]
    public void A_rate_that_cannot_be_read_beside_a_known_one_of_the_same_record_is_not_unread(string feed, TempBasalOrigin _) =>
        Map(At(feed, 0, "\"0,8\"", null), At(feed, 0, "0.8", 3600))
            .Records.Should().NotBeEmpty().And.OnlyContain(record => !record.IsUnread);

    [Theory]
    [InlineData("\"timestamp\":\"2026-12-03T10:00:00Z\"")]
    [InlineData("\"timestamp\":\"someday\",\"softDeleted\":true")]
    public void A_record_with_no_time_counts_as_read_once_its_guid_has_one_or_is_deleted(string later)
    {
        static GlookoTempBasals Sent(string fields) =>
            Map(("temporaryBasals", $"{{\"guid\":\"a\",{fields},\"rate\":1,\"duration\":3600}}"));

        var untimed = Sent("\"timestamp\":\"someday\"").Records.Should().ContainSingle().Subject;

        untimed.IsUnread.Should().BeTrue();
        Sent(later).Records.Should().Contain(untimed with { IsUnread = false }).And.OnlyContain(record => !record.IsUnread);
    }

    [Fact]
    public void A_deleted_record_with_a_rate_that_could_not_be_read_counts_as_read()
    {
        var unread = Map(At("temporaryBasals", 0, "\"0,8\"", 3600)).Records.Should().ContainSingle().Subject;

        Map(("temporaryBasals", $"{{\"timestamp\":\"{Start:s}Z\",\"rate\":\"0,8\",\"softDeleted\":true}}"))
            .Records.Should().ContainSingle().Which.Should().Be(unread with { At = null, IsUnread = false });
    }

    [Fact]
    public void A_temp_basal_sent_as_a_percentage_alone_is_not_unread() =>
        Map(("temporaryBasals", $"{{\"timestamp\":\"{Start:s}Z\",\"duration\":1800,\"percent\":50,\"tempBasalType\":\"percent\"}}"))
            .Records.Should().ContainSingle().Which.IsUnread.Should().BeFalse();

    [Theory]
    [InlineData("temporaryBasals", "\"someday\"")]
    [InlineData("scheduledBasals", "\"someday\"")]
    [InlineData("suspendBasals", "\"someday\"")]
    [InlineData("temporaryBasals", "null")]
    public void A_record_with_no_time_that_can_be_read_is_unread(string feed, string time)
    {
        var mapped = Map((feed, $"{{\"timestamp\":{time},\"rate\":1,\"duration\":3600}}"), At(feed, 0, "1", 3600));

        mapped.Spans.Should().ContainSingle();
        var untimed = mapped.Records.Should().ContainSingle(record => record.IsUnread).Subject;
        untimed.At.Should().BeNull();
        untimed.Key.Should().NotContain("someday");
        mapped.Records.Should().ContainSingle(record => !record.IsUnread);
    }
}
