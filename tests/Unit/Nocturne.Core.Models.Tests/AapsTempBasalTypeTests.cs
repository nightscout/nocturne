using FluentAssertions;
using Nocturne.Core.Models.V4;
using Xunit;

namespace Nocturne.Core.Models.Tests;

public class AapsTempBasalTypeTests
{
    [Theory]
    [InlineData("PUMP_SUSPEND", TempBasalOrigin.Suspended)]
    [InlineData("EMULATED_PUMP_SUSPEND", TempBasalOrigin.Suspended)]
    [InlineData("FAKE_EXTENDED", TempBasalOrigin.ExtendedBolus)]
    [InlineData("SUPERBOLUS", TempBasalOrigin.Superbolus)]
    [InlineData("NORMAL", null)]
    [InlineData("fake_extended", null)]
    [InlineData(null, null)]
    public void OriginOf_ReadsTheTypeAapsSends(string? type, TempBasalOrigin? expected) =>
        AapsTempBasalType.OriginOf(type).Should().Be(expected);
}
