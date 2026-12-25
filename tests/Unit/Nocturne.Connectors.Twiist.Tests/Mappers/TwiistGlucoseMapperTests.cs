using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.Connectors.Twiist.Mappers;
using Nocturne.Connectors.Twiist.Models;
using Nocturne.Connectors.Twiist.Utilities;
using Nocturne.Core.Models.V4;
using Xunit;

namespace Nocturne.Connectors.Twiist.Tests.Mappers;

public class TwiistGlucoseMapperTests
{
    [Theory]
    [InlineData("Flat", GlucoseDirection.Flat)]
    [InlineData("SingleUp", GlucoseDirection.SingleUp)]
    [InlineData("SingleDown", GlucoseDirection.SingleDown)]
    [InlineData("DoubleUp", GlucoseDirection.DoubleUp)]
    [InlineData("DoubleDown", GlucoseDirection.DoubleDown)]
    [InlineData("FortyFiveUp", GlucoseDirection.FortyFiveUp)]
    [InlineData("FortyFiveDown", GlucoseDirection.FortyFiveDown)]
    [InlineData("RateOutOfRange", GlucoseDirection.RateOutOfRange)]
    [InlineData("NotComputable", GlucoseDirection.NotComputable)]
    public void ParseTrend_ReadsTheSummaryTrendNames(string trend, GlucoseDirection expected)
    {
        TwiistGlucoseMapper.ParseTrend(trend).Should().Be(expected);
    }

    [Theory]
    [InlineData("UP", GlucoseDirection.SingleUp)]
    [InlineData("DOWN", GlucoseDirection.SingleDown)]
    [InlineData("DOUBLE_UP", GlucoseDirection.DoubleUp)]
    [InlineData("DOUBLE_DOWN", GlucoseDirection.DoubleDown)]
    [InlineData("FORTY_FIVE_UP", GlucoseDirection.FortyFiveUp)]
    [InlineData("FORTY_FIVE_DOWN", GlucoseDirection.FortyFiveDown)]
    public void ParseTrend_ReadsTheArrowNames(string trend, GlucoseDirection expected)
    {
        TwiistGlucoseMapper.ParseTrend(trend).Should().Be(expected);
    }

    [Theory]
    [InlineData("flat", GlucoseDirection.Flat)]
    [InlineData("FLAT", GlucoseDirection.Flat)]
    [InlineData("fOrTyFiVeUp", GlucoseDirection.FortyFiveUp)]
    public void ParseTrend_IsCaseInsensitive(string trend, GlucoseDirection expected)
    {
        // The lookup uses OrdinalIgnoreCase, so a name that differs only in case is the same key —
        // listing both spellings as separate entries would throw when the table is built.
        TwiistGlucoseMapper.ParseTrend(trend).Should().Be(expected);
    }

    [Theory]
    [InlineData(null, GlucoseDirection.None)]
    [InlineData("", GlucoseDirection.None)]
    public void ParseTrend_ReportsNoDirectionWhenTheSummaryCarriesNoTrend(string? trend, GlucoseDirection expected)
    {
        TwiistGlucoseMapper.ParseTrend(trend).Should().Be(expected);
    }

    [Fact]
    public void ParseTrend_ReportsNotComputableForAnUnrecognisedName()
    {
        TwiistGlucoseMapper.ParseTrend("sideways").Should().Be(GlucoseDirection.NotComputable);
    }

    private static readonly DateTime At = new(2026, 6, 16, 22, 42, 0, DateTimeKind.Utc);

    /// <summary>The records are 110 mg/dL at 0 s and <paramref name="newest"/> at 300 s, and the trend is of <paramref name="trendAt"/>.</summary>
    [Theory]
    [InlineData(0, null, null)]
    [InlineData(0, 300, null)]
    [InlineData(0, 0, 0)]
    [InlineData(120, null, 300)]
    [InlineData(120, 300, 300)]
    [InlineData(120, 329, 300)]
    [InlineData(120, 271, 300)]
    [InlineData(120, 0, 0)]
    [InlineData(120, 150, null)]
    [InlineData(120, 600, null)]
    public void TheTrend_GoesOnlyToTheReadingOfItsOwnTime(double newest, int? trendAt, int? expected)
    {
        var summary = new TwiistSummary
        {
            LastGlucoseTrend = "DoubleDown",
            LastGlucoseDate = trendAt is { } seconds ? At.AddSeconds(seconds) : null,
        };

        var readings = new TwiistGlucoseMapper(NullLogger.Instance)
            .MapGlucoseRecords([new GlucoseRecord(At.AddSeconds(300), newest), new GlucoseRecord(At, 110)], summary);

        readings.Where(sg => sg.Direction != GlucoseDirection.None).Select(sg => (sg.Timestamp, sg.Direction))
            .Should().Equal(expected is { } at ? [(At.AddSeconds(at), GlucoseDirection.DoubleDown)] : []);
    }
}
