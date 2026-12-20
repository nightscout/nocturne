using Nocturne.Infrastructure.Data.Mappers.V4;

namespace Nocturne.Infrastructure.Data.Tests.Mappers;

public class DeviceEventMapperTests
{
    [Theory]
    [Trait("Category", "Unit")]
    [InlineData("ReservoirChange", DeviceEventType.ReservoirChange)]
    [InlineData("reservoirchange", DeviceEventType.ReservoirChange)]
    [InlineData("NoLongerAKind", DeviceEventType.Unknown)]
    [InlineData("999", DeviceEventType.Unknown)]
    [InlineData("3", DeviceEventType.Unknown)]
    [InlineData(" SiteChange ", DeviceEventType.Unknown)]
    [InlineData("SiteChange,Unknown", DeviceEventType.Unknown)]
    [InlineData("Unknown", DeviceEventType.Unknown)]
    [InlineData("", DeviceEventType.Unknown)]
    [InlineData("Site Change", DeviceEventType.Unknown)]
    public void AStoredKind_ReadsWhateverItsCase(string stored, DeviceEventType expected) =>
        DeviceEventMapper.EventTypeOf(stored).Should().Be(expected);
}
