using FluentAssertions;
using Nocturne.Connectors.CareLink.Mappers;
using Nocturne.Connectors.CareLink.Models;
using Nocturne.Core.Models;
using Xunit;

namespace Nocturne.Connectors.CareLink.Tests.Mappers;

public class CareLinkReservoirChangeMapperTests
{
    private const long Start = 1767261600000;
    private const long Minute = 60_000;

    private static CareLinkReservoirReading At(double units, long minutesAfterStart) =>
        new(units, Start + minutesAfterStart * Minute);

    [Fact]
    public void Map_WhenTheLevelRises_RecordsAChangeDatedAtTheLaterReading()
    {
        var change = CareLinkReservoirChangeMapper.Map(At(12.5, 0), At(300, 5), "BLE");

        change.Should().NotBeNull();
        change!.EventType.Should().Be(DeviceEventType.ReservoirChange);
        change.Mills.Should().Be(Start + 5 * Minute);
        change.Device.Should().Be("CareLink BLE");
        change.Notes.Should().Be("Reservoir level rose from 12.5 U to 300 U");
        change.SyncIdentifier.Should().Be(change.LegacyId);
    }

    [Theory]
    [InlineData(100, 95)]
    [InlineData(100, 100)]
    [InlineData(100, 109.9)]
    public void Map_WhenTheLevelDoesNotRiseByTheMinimum_RecordsNothing(double before, double after)
    {
        CareLinkReservoirChangeMapper.Map(At(before, 0), At(after, 5), "BLE").Should().BeNull();
    }

    [Fact]
    public void Map_WithNoEarlierReading_RecordsNothing()
    {
        CareLinkReservoirChangeMapper.Map(null, At(300, 0), "BLE").Should().BeNull();
    }

    /// <summary>
    /// The change is dated at the later reading, so a rise seen across a long gap would date the
    /// reservoir younger than it is.
    /// </summary>
    [Theory]
    [InlineData(180, true)]
    [InlineData(181, false)]
    public void Map_RecordsARiseOnlyWhenTheReadingsAreCloseEnoughToDateIt(long minutesApart, bool expected)
    {
        var change = CareLinkReservoirChangeMapper.Map(At(12, 0), At(300, minutesApart), "BLE");

        (change is not null).Should().Be(expected);
    }

    [Fact]
    public void Map_KeysTheChangeOnTheEarlierReading_SoALaterOfferOfTheSameChangeIsTheSameRecord()
    {
        var first = CareLinkReservoirChangeMapper.Map(At(12, 0), At(300, 5), "BLE")!;
        var offeredAgain = CareLinkReservoirChangeMapper.Map(At(12, 0), At(299, 10), "BLE")!;

        offeredAgain.SyncIdentifier.Should().Be(first.SyncIdentifier);
    }

    [Theory]
    [InlineData(null, 1767261600000L)]
    [InlineData(-1d, 1767261600000L)]
    [InlineData(150d, 0L)]
    public void Read_WithoutALevelOrAnUploadTime_ReadsNothing(double? units, long uploadedAt)
    {
        var data = new CareLinkData
        {
            ReservoirRemainingUnits = units,
            LastMedicalDeviceDataUpdateServerTime = uploadedAt,
        };

        CareLinkReservoirChangeMapper.Read(data).Should().BeNull();
    }

    [Fact]
    public void Read_TakesTheLevelAsOfThePumpsLastUpload()
    {
        var data = new CareLinkData
        {
            ReservoirRemainingUnits = 150,
            CurrentServerTime = Start + 30 * Minute,
            LastMedicalDeviceDataUpdateServerTime = Start,
        };

        CareLinkReservoirChangeMapper.Read(data).Should().Be(new CareLinkReservoirReading(150, Start));
    }

    [Fact]
    public void IsNewer_IsFalseForTheSameUpload_SoAPumpThatHasNotUploadedSaysNothingNew()
    {
        CareLinkReservoirChangeMapper.IsNewer(At(12, 0), At(300, 0)).Should().BeFalse();
        CareLinkReservoirChangeMapper.IsNewer(At(12, 0), At(300, 5)).Should().BeTrue();
        CareLinkReservoirChangeMapper.IsNewer(null, At(300, 0)).Should().BeTrue();
    }

    [Theory]
    [InlineData(100, 5, false)]
    [InlineData(99, 5, true)]
    [InlineData(100, 30, true)]
    public void ShouldRemember_ReplacesTheReadingWhenTheLevelMovedOrTheReadingIsOld(
        double units, long minutesLater, bool expected)
    {
        CareLinkReservoirChangeMapper.ShouldRemember(At(100, 0), At(units, minutesLater)).Should().Be(expected);
    }
}
