using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.Glooko.Mappers;
using Nocturne.Connectors.Glooko.Models;
using Nocturne.Tests.Shared.Connectors;
using Xunit;

namespace Nocturne.Connectors.Glooko.Tests.Mappers;

/// <summary>The raw start every temp basal id holds reads back, whichever feed and time zone history it was made under.</summary>
public class GlookoTempBasalIdTests
{
    private static readonly DateTime RawStart = new(2026, 4, 28, 10, 0, 0, DateTimeKind.Utc);

    private static GlookoTempBasalMapper Mapper(string zone) =>
        new("glooko-connector", OneZoneGlookoTime.In(zone), NullLogger.Instance);

    [Theory]
    [InlineData("America/New_York")]
    [InlineData("Australia/Sydney")]
    public void Every_id_the_mapper_makes_reads_back_as_the_raw_start(string zone)
    {
        var x = new DateTimeOffset(RawStart).ToUnixTimeSeconds();
        const string timestamp = "2026-04-28T10:00:00Z";
        var mapper = Mapper(zone);

        var spans = mapper.TransformV3ToTempBasals(new GlookoV3GraphResponse
        {
            Series = new GlookoV3Series
            {
                SuspendBasal = [new GlookoV3BasalDataPoint { X = x }],
                LgsPlgs = [new GlookoV3LgsPlgsDataPoint { X = x }],
                TemporaryBasal = [new GlookoV3BasalDataPoint { X = x, Y = 1 }],
                ScheduledBasal = [new GlookoV3BasalDataPoint { X = x, Y = 1 }],
            },
        }).Spans;
        spans.AddRange(mapper.TransformV2ToTempBasals(new GlookoBatchData
        {
            TempBasals = [new GlookoTempBasal { Timestamp = timestamp, Rate = 1 }],
            ScheduledBasals = [new GlookoBasal { Timestamp = timestamp, Rate = 1 }],
            SuspendBasals = [new GlookoSuspendBasal { Timestamp = timestamp }],
        }).Spans);

        spans.Select(span => span.LegacyId).Should().OnlyHaveUniqueItems().And.HaveCount(7);
        spans.Should().OnlyContain(span => span.StartTimestamp != RawStart);
        spans.Select(span => GlookoTempBasalId.PositionOf(span.LegacyId!)).Should()
            .AllBeEquivalentTo(new SourcePosition(string.Empty, RawStart.Ticks));
    }

    [Theory]
    [InlineData("glooko_tempbasal_")]
    [InlineData("glooko_tempbasal_12x")]
    [InlineData("glooko_tempbasal_-12")]
    [InlineData("glooko_bolus_1779230416")]
    [InlineData("tempbasal_1779230416")]
    [InlineData("twiist_tempbasal_1779230416")]
    [InlineData("1779230416")]
    public void An_id_of_another_shape_holds_no_position(string legacyId) =>
        GlookoTempBasalId.PositionOf(legacyId).Should().BeNull();
}
