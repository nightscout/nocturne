using FluentAssertions;
using Nocturne.Core.Models.Projections;
using Nocturne.Core.Models.V4;
using Xunit;

namespace Nocturne.Core.Models.Tests.V4;

[Trait("Category", "Unit")]
public class SensorGlucoseWireFieldsTests
{
    [Theory]
    [InlineData("Invalid", SensorGlucoseQuality.Invalid)]
    [InlineData("invalid", SensorGlucoseQuality.Invalid)]
    [InlineData("UNCERTAIN", SensorGlucoseQuality.Uncertain)]
    [InlineData("valid", SensorGlucoseQuality.Valid)]
    public void ParseQuality_ReadsANameInAnyCase(string text, SensorGlucoseQuality expected) =>
        SensorGlucoseWireFields.ParseQuality(text).Should().Be(expected);

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("0")]
    [InlineData("2")]
    [InlineData("bad")]
    [InlineData(" Invalid")]
    public void ParseQuality_RefusesAnythingButAName(string? text) =>
        SensorGlucoseWireFields.ParseQuality(text).Should().BeNull();

    [Fact]
    public void FitSensorStatus_KeepsAStatusThatFits()
    {
        var status = new string('a', 64);

        SensorGlucoseWireFields.FitSensorStatus(status).Should().BeSameAs(status);
        SensorGlucoseWireFields.FitSensorStatus(null).Should().BeNull();
    }

    [Fact]
    public void FitSensorStatus_CutsToTheColumn()
    {
        SensorGlucoseWireFields.FitSensorStatus(new string('a', 65)).Should().Be(new string('a', 64));
    }

    [Fact]
    public void FitSensorStatus_NeverCutsASurrogatePairInHalf()
    {
        var status = new string('a', 63) + "\U0001F600" + "b";

        SensorGlucoseWireFields.FitSensorStatus(status).Should().Be(new string('a', 63));
    }

    [Fact]
    public void AnUploadTheColumnsHold_KeepsNothingBesideThem()
    {
        var entry = new Entry { Quality = "Invalid", SensorStatus = "G7:Errors" };

        SensorGlucoseWireFields.Keep(entry, null).Should().BeNull();
    }

    [Fact]
    public void AKeptUploadIsServedWhileItStillReadsAsTheColumns()
    {
        var entry = new Entry { Quality = "invalid", SensorStatus = new string('s', 70) };
        var reading = new SensorGlucose
        {
            Mgdl = 40,
            Quality = SensorGlucoseQuality.Invalid,
            SensorStatus = new string('s', 64),
            AdditionalProperties = SensorGlucoseWireFields.Keep(entry, null),
        };

        var served = EntryProjection.FromSensorGlucose(reading);

        served.Quality.Should().Be("invalid");
        served.SensorStatus.Should().Be(new string('s', 70));
    }

    [Fact]
    public void AColumnALaterWriteChanged_WinsOverTheKeptUpload()
    {
        var entry = new Entry { Quality = "invalid", SensorStatus = new string('s', 70) };
        var reading = new SensorGlucose
        {
            Mgdl = 140,
            Quality = SensorGlucoseQuality.Valid,
            SensorStatus = "G7:ok",
            AdditionalProperties = SensorGlucoseWireFields.Keep(entry, null),
        };

        var served = EntryProjection.FromSensorGlucose(reading);

        served.Quality.Should().Be("Valid");
        served.SensorStatus.Should().Be("G7:ok");
    }

    [Fact]
    public void AnUnknownQualityIsServedAsSentWhileTheColumnHoldsNone()
    {
        var reading = new SensorGlucose
        {
            Mgdl = 140,
            AdditionalProperties = SensorGlucoseWireFields.Keep(new Entry { Quality = "bad" }, null),
        };

        EntryProjection.FromSensorGlucose(reading).Quality.Should().Be("bad");
        EntryProjection.FromSensorGlucose(new SensorGlucose
        {
            Mgdl = 140,
            Quality = SensorGlucoseQuality.Uncertain,
            AdditionalProperties = reading.AdditionalProperties,
        }).Quality.Should().Be("Uncertain");
    }
}
