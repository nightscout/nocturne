using Nocturne.Core.Models.Widget;
using Nocturne.Core.Models.V4;
using FluentAssertions;
using Nocturne.Core.Models;
using Nocturne.Widget.Contracts.Helpers;
using Xunit;

namespace Nocturne.Widget.Contracts.Tests.Helpers;

public class DirectionHelperTests
{
    [Theory]
    [InlineData("FortyFiveUp", "FORTYFIVEUP")]
    [InlineData("FORTY_FIVE_UP", "FORTYFIVEUP")]
    [InlineData("forty five up", "FORTYFIVEUP")]
    [InlineData("NONE", "NONE")]
    [InlineData("None", "NONE")]
    [InlineData("NOT COMPUTABLE", "NOTCOMPUTABLE")]
    [InlineData("NotComputable", "NOTCOMPUTABLE")]
    [InlineData("rate-out-of-range", "RATEOUTOFRANGE")]
    [InlineData("RATE OUT OF RANGE", "RATEOUTOFRANGE")]
    [InlineData("CGM ERROR", "CGMERROR")]
    [InlineData("CgmError", "CGMERROR")]
    public void Normalize_folds_casing_and_separator_variants(string direction, string expected)
    {
        DirectionHelper.Normalize(direction).Should().Be(expected);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void Normalize_yields_nothing_for_an_absent_direction(string? direction)
    {
        DirectionHelper.Normalize(direction).Should().BeEmpty();
    }

    [Theory]
    [InlineData("NONE")]
    [InlineData("None")]
    [InlineData("NOT COMPUTABLE")]
    [InlineData("NotComputable")]
    [InlineData("Sideways")]
    [InlineData("")]
    [InlineData(null)]
    public void A_direction_no_arrow_expresses_gets_the_unknown_mark(string? direction)
    {
        DirectionHelper.GetArrowText(direction).Should().Be(DirectionHelper.UnknownArrow);
        DirectionHelper.GetFluentGlyph(direction).Should().Be(DirectionHelper.FluentUnknownGlyph);
        DirectionHelper.GetFluentRotation(direction).Should().BeNull();
    }

    [Theory]
    [InlineData("RATE OUT OF RANGE")]
    [InlineData("RateOutOfRange")]
    [InlineData("CGM ERROR")]
    [InlineData("CgmError")]
    public void A_direction_the_CGM_reported_as_unusable_gets_the_warning_mark(string direction)
    {
        DirectionHelper.GetFluentGlyph(direction).Should().Be(DirectionHelper.FluentWarningGlyph);
        DirectionHelper.GetFluentRotation(direction).Should().BeNull();
        DirectionHelper.GetDirectionLabel(direction).Should().NotBe("Unknown");
    }

    [Theory]
    [InlineData("RATE OUT OF RANGE", "Rate out of range")]
    [InlineData("RateOutOfRange", "Rate out of range")]
    [InlineData("CGM ERROR", "Sensor error")]
    [InlineData("CgmError", "Sensor error")]
    [InlineData("NOT COMPUTABLE", "Not computable")]
    [InlineData("FORTY_FIVE_UP", "Rising slowly")]
    public void GetDirectionLabel_states_the_direction_the_CGM_reported(
        string direction,
        string expected)
    {
        DirectionHelper.GetDirectionLabel(direction).Should().Be(expected);
    }

    /// <summary>
    /// Every direction the backend can send must land on a mark chosen for it, in either spelling
    /// it arrives in. Only <see cref="Direction.Flat"/> may render as the stable arrow.
    /// </summary>
    [Fact]
    public void No_direction_but_Flat_renders_as_the_stable_one()
    {
        var directions = Enum.GetValues<Direction>();
        directions.Should().HaveCountGreaterThan(1);

        foreach (var direction in directions.Where(d => d != Direction.Flat))
        {
            foreach (var spelling in new[] { direction.ToString(), direction.ToWireString() })
            {
                DirectionHelper.GetArrowText(spelling)
                    .Should().NotBe(DirectionHelper.GetArrowText(nameof(Direction.Flat)), spelling);
                DirectionHelper.GetDirectionLabel(spelling)
                    .Should().NotBe(DirectionHelper.GetDirectionLabel(nameof(Direction.Flat)), spelling);
                DirectionHelper.GetFluentRotation(spelling)
                    .Should().NotBe(DirectionHelper.GetFluentRotation(nameof(Direction.Flat)), spelling);
            }
        }
    }

    [Theory]
    [InlineData(SensorRangeSide.Above, Direction.Flat, "HIGH", "", null)]
    [InlineData(SensorRangeSide.Below, Direction.SingleDown, "LOW", "", "SingleDown")]
    [InlineData(SensorRangeSide.Above, Direction.NONE, "HIGH", "", "NONE")]
    [InlineData(null, Direction.Flat, "401", "mg/dL", "Flat")]
    public void A_reading_past_the_sensors_range_shows_the_word_without_unit_or_flat_arrow(
        SensorRangeSide? side, Direction sent, string value, string unit, string? drawn)
    {
        var reading = new V4GlucoseReading { Sgv = 401, Direction = sent, OutsideSensorRange = side };

        GlucoseFormatHelper.FormatReading(reading, GlucoseUnit.MgDl).Should().Be(value);
        GlucoseFormatHelper.FormatReadingUnit(reading, GlucoseUnit.MgDl).Should().Be(unit);
        DirectionHelper.ShownDirection(reading, stale: false).Should().Be(drawn);
    }

    [Theory]
    [InlineData(false, "SingleUp", 5.0)]
    [InlineData(true, null, null)]
    public void A_stale_reading_has_no_direction_and_no_change(bool stale, string? direction, double? delta)
    {
        var reading = new V4GlucoseReading { Sgv = 120, Direction = Direction.SingleUp, Delta = 5 };

        DirectionHelper.ShownDirection(reading, stale).Should().Be(direction);
        DirectionHelper.ShownDelta(reading, stale).Should().Be(delta);
    }
}
