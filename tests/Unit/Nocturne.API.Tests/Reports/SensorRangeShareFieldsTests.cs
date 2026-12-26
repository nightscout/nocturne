using FluentAssertions;
using Nocturne.API.Reports;
using Nocturne.Core.Models;
using Xunit;

namespace Nocturne.API.Tests.Reports;

[Trait("Category", "Unit")]
public class SensorRangeShareFieldsTests
{
    private static (object? Below, object? Above) Row(SensorRangeShare? share, bool anyReading)
    {
        var row = new Dictionary<string, object?>();
        SensorRangeShareFields.Put(row, share, anyReading);
        return (row[SensorRangeShareFields.Below], row[SensorRangeShareFields.Above]);
    }

    [Fact]
    public void A_row_without_readings_has_no_share_and_one_with_measured_readings_has_a_share_of_zero()
    {
        Row(null, anyReading: false).Should().Be((null, null));
        Row(null, anyReading: true).Should().Be((0d, 0d));
    }

    [Fact]
    public void A_share_that_is_not_zero_never_reads_as_zero()
    {
        Row(new SensorRangeShare(0.0001, 12.346), anyReading: true).Should().Be((0.01, 12.35));
    }
}
