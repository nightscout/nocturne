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
    public void AKeptUploadAWriteReplaced_DoesNotComeBackAfterAnother()
    {
        var kept = SensorGlucoseWireFields.Keep(new Entry { Quality = "bad", SensorStatus = new string('s', 70) }, null);

        var afterFirst = SensorGlucoseWireFields.Settled(kept, null, SensorGlucoseQuality.Valid, "X", null);
        var afterSecond = SensorGlucoseWireFields.Settled(afterFirst, null, null, new string('s', 64), null);

        afterFirst.Should().BeNull();
        var served = EntryProjection.FromSensorGlucose(new SensorGlucose
        {
            Mgdl = 140,
            SensorStatus = new string('s', 64),
            AdditionalProperties = afterSecond,
        });
        served.Quality.Should().BeNull();
        served.SensorStatus.Should().Be(new string('s', 64));
    }

    [Fact]
    public void AWriteThatKeepsTheColumns_KeepsTheUpload()
    {
        var kept = SensorGlucoseWireFields.Keep(new Entry { Quality = "invalid" }, new() { ["units"] = "mg/dl" });

        SensorGlucoseWireFields.Settled(kept, null, SensorGlucoseQuality.Invalid, null, null).Should().BeSameAs(kept);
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

    [Theory]
    [InlineData("Above", SensorRangeSide.Above, "Above")]
    [InlineData("BELOW", SensorRangeSide.Below, "BELOW")]
    [InlineData("high", null, "high")]
    public void TheSideOfTheSensorsRangeIsReadByNameAndServedAsSent(string sent, SensorRangeSide? read, string served)
    {
        var kept = SensorGlucoseWireFields.Keep(new Entry { OutsideSensorRange = sent }, null);
        var side = SensorGlucoseWireFields.ParseRangeSide(sent);

        side.Should().Be(read);
        EntryProjection.FromSensorGlucose(new SensorGlucose { Mgdl = 401, OutsideSensorRange = side, AdditionalProperties = kept })
            .OutsideSensorRange.Should().Be(served);
        SensorGlucoseWireFields.Settled(kept, null, null, null, side).Should().BeSameAs(kept);
    }

    [Theory]
    [InlineData("Flat", GlucoseDirection.Flat, false)]
    [InlineData("NOT COMPUTABLE", GlucoseDirection.NotComputable, false)]
    [InlineData("NotComputable", GlucoseDirection.NotComputable, true)]
    [InlineData("flat", GlucoseDirection.Flat, true)]
    [InlineData("CGM ERROR", GlucoseDirection.CgmError, false)]
    [InlineData("TripleUp", GlucoseDirection.TripleUp, false)]
    [InlineData("TripleDown", GlucoseDirection.TripleDown, false)]
    [InlineData("sideways", null, true)]
    [InlineData(null, null, false)]
    public void TheDirectionIsServedAsSent(string? sent, GlucoseDirection? read, bool besideTheColumn)
    {
        var kept = SensorGlucoseWireFields.Keep(new Entry { Direction = sent }, null);
        var direction = SensorGlucoseWireFields.ParseDirection(sent);

        direction.Should().Be(read);
        (kept is not null).Should().Be(besideTheColumn);
        EntryProjection.FromSensorGlucose(new SensorGlucose { Mgdl = 120, Direction = direction, AdditionalProperties = kept })
            .Direction.Should().Be(sent);
        SensorGlucoseWireFields.Settled(kept, direction, null, null, null).Should().BeSameAs(kept);
    }

    [Fact]
    public void ADirectionALaterWriteChanged_WinsOverTheKeptUpload()
    {
        var kept = SensorGlucoseWireFields.Keep(new Entry { Direction = "sideways" }, null);

        SensorGlucoseWireFields.Settled(kept, GlucoseDirection.Flat, null, null, null).Should().BeNull();
        EntryProjection.FromSensorGlucose(new SensorGlucose { Mgdl = 120, Direction = GlucoseDirection.Flat, AdditionalProperties = kept })
            .Direction.Should().Be("Flat");
    }

    [Fact]
    public void ASideALaterWriteChanged_WinsOverTheKeptUpload()
    {
        var kept = SensorGlucoseWireFields.Keep(new Entry { OutsideSensorRange = "above" }, null);

        SensorGlucoseWireFields.Settled(kept, null, null, null, null).Should().BeNull();
        EntryProjection.FromSensorGlucose(new SensorGlucose { Mgdl = 150, AdditionalProperties = kept })
            .OutsideSensorRange.Should().BeNull();
    }
}
