using Nocturne.Infrastructure.Data.Mappers.V4;

namespace Nocturne.Infrastructure.Data.Tests.Mappers;

public class DeviceEventMapperTests
{
    [Theory]
    [Trait("Category", "Unit")]
    [InlineData("ReservoirChange", DeviceEventType.ReservoirChange)]
    [InlineData("reservoirchange", DeviceEventType.ReservoirChange)]
    [InlineData("NoLongerAKind", DeviceEventType.SiteChange)]
    public void AStoredKind_ReadsWhateverItsCase(string stored, DeviceEventType expected) =>
        DeviceEventMapper.EventTypeOf(stored).Should().Be(expected);
}
