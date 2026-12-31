using FluentAssertions;
using Nocturne.Core.Models.V4;
using Xunit;

namespace Nocturne.Core.Models.Tests.V4;

[Trait("Category", "Unit")]
public class SensorGlucoseQualityRulesTests
{
    [Theory]
    [InlineData(76, null, true)]
    [InlineData(76, SensorGlucoseQuality.Uncertain, true)]
    [InlineData(76, SensorGlucoseQuality.Invalid, false)]
    [InlineData(0, null, false)]
    public void CountsInStatistics_NeedsAValueTheSensorTrusts(double mgdl, SensorGlucoseQuality? quality, bool counts)
    {
        new SensorGlucose { Mgdl = mgdl, Quality = quality }.CountsInStatistics().Should().Be(counts);
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData(SensorGlucoseQuality.Valid, true)]
    [InlineData(SensorGlucoseQuality.Uncertain, true)]
    [InlineData(SensorGlucoseQuality.Invalid, false)]
    public void IsTrusted_LeavesOutOnlyInvalid(SensorGlucoseQuality? quality, bool trusted)
    {
        new SensorGlucose { Mgdl = 76, Quality = quality }.IsTrusted().Should().Be(trusted);
    }

    [Theory]
    [InlineData(76, null, true)]
    [InlineData(76, SensorGlucoseQuality.Uncertain, true)]
    [InlineData(76, SensorGlucoseQuality.Invalid, false)]
    [InlineData(0, null, false)]
    [InlineData(0, SensorGlucoseQuality.Valid, false)]
    public void HasUsableValue_NeedsAValueTheSensorTrusts(double mgdl, SensorGlucoseQuality? quality, bool usable)
    {
        new SensorGlucose { Mgdl = mgdl, Quality = quality }.HasUsableValue().Should().Be(usable);
    }
}
