using FluentAssertions;
using Nocturne.Core.Models.V4;
using Xunit;

namespace Nocturne.Core.Models.Tests.V4;

[Trait("Category", "Unit")]
public class DeviceRenewalsTests
{
    [Fact]
    public void Sensor_IsAStartOrAChange() =>
        DeviceRenewals.Sensor.Should().BeEquivalentTo([DeviceEventType.SensorStart, DeviceEventType.SensorChange]);

    [Fact]
    public void Site_IsASiteCannulaOrPod() =>
        DeviceRenewals.Site.Should().BeEquivalentTo(
        [
            DeviceEventType.SiteChange,
            DeviceEventType.CannulaChange,
            DeviceEventType.PodChange,
            DeviceEventType.PodActivated,
        ]);

    [Fact]
    public void Reservoir_IsAnInsulinOrReservoirChange() =>
        DeviceRenewals.Reservoir.Should().BeEquivalentTo(
            [DeviceEventType.InsulinChange, DeviceEventType.ReservoirChange]);

    [Fact]
    public void PumpBattery_IsABatteryChange() =>
        DeviceRenewals.PumpBattery.Should().BeEquivalentTo([DeviceEventType.PumpBatteryChange]);

    [Fact]
    public void All_IsEveryKindOfTheFourSets() =>
        DeviceRenewals.All.Should().BeEquivalentTo(
        [
            DeviceEventType.SensorStart, DeviceEventType.SensorChange,
            DeviceEventType.SiteChange, DeviceEventType.CannulaChange, DeviceEventType.PodChange, DeviceEventType.PodActivated,
            DeviceEventType.InsulinChange, DeviceEventType.ReservoirChange,
            DeviceEventType.PumpBatteryChange,
        ]);

    [Theory]
    [InlineData(LegacyConsumableKind.Sensor)]
    [InlineData(LegacyConsumableKind.Site)]
    [InlineData(LegacyConsumableKind.Reservoir)]
    [InlineData(LegacyConsumableKind.PumpBattery)]
    public void OfAKind_IsItsSet_AndEveryMemberReadsBackAsThatKind(LegacyConsumableKind kind)
    {
        DeviceRenewals.Of(kind).Should().NotBeEmpty();
        DeviceRenewals.Of(kind).Should().OnlyContain(t => DeviceRenewals.KindOf(t) == kind);
    }

    [Fact]
    public void OfAnUndefinedKind_Throws() =>
        FluentActions.Invoking(() => DeviceRenewals.Of((LegacyConsumableKind)99))
            .Should().Throw<ArgumentOutOfRangeException>();

    [Fact]
    public void ATransmitterAndSensorInsert_RenewsNothing() =>
        DeviceRenewals.KindOf(DeviceEventType.TransmitterSensorInsert).Should().BeNull();

    [Fact]
    public void Unknown_RenewsNothing() => DeviceRenewals.KindOf(DeviceEventType.Unknown).Should().BeNull();

    [Fact]
    public void EveryKind_RenewsAtMostOneThing_AndOnlyTheKindsOfTheSetsRenewAnything()
    {
        var members = Enum.GetValues<LegacyConsumableKind>().SelectMany(k => DeviceRenewals.Of(k)).ToList();

        members.Should().OnlyHaveUniqueItems();
        foreach (var type in Enum.GetValues<DeviceEventType>())
            (DeviceRenewals.KindOf(type) is not null).Should().Be(members.Contains(type), type.ToString());
    }
}
