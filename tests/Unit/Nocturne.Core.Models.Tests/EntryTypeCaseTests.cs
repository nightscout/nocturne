using FluentAssertions;
using Xunit;

namespace Nocturne.Core.Models.Tests;

/// <summary>An entry's type is stored in lower case, so its case changes nothing that is kept of the entry.</summary>
[Trait("Category", "Unit")]
public class EntryTypeCaseTests
{
    [Theory]
    [InlineData("mbg")]
    [InlineData("MBG")]
    public void A_meter_reading_keeps_that_it_is_no_calibration(string type)
    {
        var kept = EntryUploadedFields.Keep(new Entry { Type = type, IsCalibration = false });

        kept.Should().ContainKey("isCalibration").WhoseValue.Should().Be(false);
    }

    [Theory]
    [InlineData("cal", true)]
    [InlineData("CAL", true)]
    [InlineData("mbg", null)]
    public void A_patch_that_leaves_a_calibration_one_keeps_the_mark(string patchedType, bool? expected)
    {
        var patched = new Entry { Type = patchedType, IsCalibration = true };

        EntryTypePatch.SettleCalibration(patched, "cal", namesIsCalibration: false);

        patched.IsCalibration.Should().Be(expected);
    }
}
