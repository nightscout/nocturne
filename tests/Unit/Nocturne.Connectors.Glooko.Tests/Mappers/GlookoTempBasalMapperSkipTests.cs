using System.Text.Json;
using FluentAssertions;
using Nocturne.Connectors.Glooko.Mappers;
using Nocturne.Connectors.Glooko.Models;
using Nocturne.Tests.Shared.Connectors;
using Nocturne.Tests.Shared.Logging;
using Xunit;

namespace Nocturne.Connectors.Glooko.Tests.Mappers;

/// <summary>A basal record the mapper cannot read is dropped, and the batch says so.</summary>
public class GlookoTempBasalMapperSkipTests
{
    private const string Readable = """{"timestamp":"2026-12-03T10:00:00Z","rate":1,"duration":600}""";

    private readonly ListLogger _log = new();

    private GlookoTempBasalMapper Mapper() => new("glooko-connector", OneZoneGlookoTime.In("UTC"), _log);

    private GlookoTempBasals V2(string json) =>
        Mapper().TransformV2ToTempBasals(JsonSerializer.Deserialize<GlookoBatchData>(json)!);

    private GlookoTempBasals V3(string json) =>
        Mapper().TransformV3ToTempBasals(JsonSerializer.Deserialize<GlookoV3GraphResponse>(json)!);

    [Theory]
    [InlineData("temporaryBasals", "null")]
    [InlineData("scheduledBasals", "null")]
    [InlineData("suspendBasals", "null")]
    [InlineData("temporaryBasals", """{"timestamp":"","rate":1}""")]
    [InlineData("scheduledBasals", """{"timestamp":"  ","rate":1}""")]
    [InlineData("suspendBasals", """{"timestamp":"not a time"}""")]
    [InlineData("temporaryBasals", """{"rate":1}""")]
    public void A_V2_record_it_cannot_read_is_dropped_and_marks_the_batch(string feed, string record)
    {
        var mapped = V2($$"""{"{{feed}}":[{{record}},{{Readable}}]}""");

        mapped.Spans.Should().ContainSingle();
        mapped.SkippedRecords.Should().Be(1);
    }

    [Theory]
    [InlineData("temporaryBasals", "V2 temp basal")]
    [InlineData("scheduledBasals", "V2 scheduled basal")]
    [InlineData("suspendBasals", "V2 suspend basal")]
    public void A_V2_record_with_a_timestamp_it_cannot_read_is_logged_by_its_feed(string feed, string recordType)
    {
        V2($$"""{"{{feed}}":[{"timestamp":"not a time"}]}""");

        _log.Warnings.Should().Equal(
            $"[glooko-connector] Skipping {recordType} with a timestamp that cannot be read: 'not a time'");
    }

    [Fact]
    public void Every_record_it_cannot_read_is_counted() =>
        V2($$"""{"temporaryBasals":[null,null],"scheduledBasals":[{"timestamp":""}],"suspendBasals":[{{Readable}}]}""")
            .SkippedRecords.Should().Be(3);

    [Fact]
    public void A_V2_batch_it_reads_whole_is_not_marked()
    {
        var mapped = V2($$"""{"temporaryBasals":[{{Readable}}],"scheduledBasals":[{{Readable}}],"suspendBasals":[{{Readable}}]}""");

        mapped.Spans.Should().HaveCount(3);
        mapped.SkippedRecords.Should().Be(0);
    }

    [Fact]
    public void A_V2_batch_without_basal_feeds_is_not_marked() =>
        V2("{}").Should().BeEquivalentTo(new GlookoTempBasals([], SkippedRecords: 0));

    private const string Point = """{"x":1764756000,"y":1,"duration":600}""";

    [Theory]
    [InlineData("scheduledBasal")]
    [InlineData("temporaryBasal")]
    [InlineData("suspendBasal")]
    [InlineData("lgsPlgs")]
    public void A_null_V3_point_is_dropped_and_marks_the_batch(string series)
    {
        var mapped = V3($$$"""{"series":{"{{{series}}}":[null,{{{Point}}}]}}""");

        mapped.Spans.Should().ContainSingle();
        mapped.SkippedRecords.Should().Be(1);
        _log.Messages.Should().Contain($"[glooko-connector] Dropped 1 null V3 {series} records");
    }

    [Fact]
    public void A_V3_answer_it_reads_whole_is_not_marked_and_an_interpolated_point_is_no_record()
    {
        var mapped = V3($$$"""
            {"series":{"scheduledBasal":[{{{Point}}},{"x":1764759600,"y":1,"interpolated":true}],
              "temporaryBasal":[{{{Point}}}],"suspendBasal":[{{{Point}}}],"lgsPlgs":[{{{Point}}}]}}
            """);

        mapped.Spans.Should().HaveCount(4);
        mapped.SkippedRecords.Should().Be(0);
    }

    [Fact]
    public void A_V3_answer_without_series_is_not_marked() =>
        V3("{}").Should().BeEquivalentTo(new GlookoTempBasals([], SkippedRecords: 0));
}
