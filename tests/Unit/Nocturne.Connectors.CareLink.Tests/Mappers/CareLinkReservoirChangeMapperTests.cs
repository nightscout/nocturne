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
    private const string Pump = "NG1234567H";

    private static CareLinkReservoirReading At(double units, long minutesAfterStart, string pump = Pump) =>
        new(units, Start + minutesAfterStart * Minute, pump);

    private static CareLinkData Payload(
        double? units = 150, long uploadedAt = Start, string? serial = Pump, string? family = "BLE") => new()
    {
        ReservoirRemainingUnits = units,
        LastMedicalDeviceDataUpdateServerTime = uploadedAt,
        MedicalDeviceSerialNumber = serial,
        MedicalDeviceFamily = family,
    };

    /// <summary>
    /// The earlier reading's time is the one that stays put when the change is offered again, and
    /// it errs toward an older reservoir.
    /// </summary>
    [Fact]
    public void Map_WhenTheLevelRises_RecordsAChangeDatedAtTheEarlierReading()
    {
        var change = CareLinkReservoirChangeMapper.Map(At(12.5, 0), At(300, 5), "BLE");

        change.Should().NotBeNull();
        change!.EventType.Should().Be(DeviceEventType.ReservoirChange);
        change.Mills.Should().Be(Start);
        change.Device.Should().Be("CareLink BLE");
        change.Notes.Should().BeNull();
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

    [Fact]
    public void Map_WhenTheReadingsAreOfDifferentPumps_RecordsNothing()
    {
        CareLinkReservoirChangeMapper.Map(At(40, 0, "PUMP-A"), At(150, 5, "PUMP-B"), "BLE").Should().BeNull();
    }

    [Theory]
    [InlineData(60, true)]
    [InlineData(61, false)]
    public void Map_RecordsARiseOnlyWhenTheReadingsAreCloseEnoughToDateIt(long minutesApart, bool expected)
    {
        var change = CareLinkReservoirChangeMapper.Map(At(12, 0), At(300, minutesApart), "BLE");

        (change is not null).Should().Be(expected);
    }

    [Fact]
    public void Map_OfferedAgainFromALaterReading_IsTheSameRecordAtTheSameTime()
    {
        var first = CareLinkReservoirChangeMapper.Map(At(12, 0), At(300, 5), "BLE")!;
        var offeredAgain = CareLinkReservoirChangeMapper.Map(At(12, 0), At(299, 10), "BLE")!;

        offeredAgain.SyncIdentifier.Should().Be(first.SyncIdentifier);
        offeredAgain.Mills.Should().Be(first.Mills);
    }

    [Fact]
    public void Read_TakesTheLevelAsOfThePumpsLastUpload()
    {
        var data = Payload();
        data.CurrentServerTime = Start + 30 * Minute;

        CareLinkReservoirChangeMapper.Read(data).Should().Be(new CareLinkReservoirReading(150, Start, Pump));
    }

    /// <summary>
    /// Zero and the field's largest value are what a pump out of reach or an unknown level may
    /// report, and either would read as a refill when the real level came back.
    /// </summary>
    [Theory]
    [InlineData(null)]
    [InlineData(-1d)]
    [InlineData(0d)]
    [InlineData(400.1)]
    [InlineData(65535d)]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    public void Read_WithALevelNoReservoirHolds_ReadsNothing(double? units)
    {
        CareLinkReservoirChangeMapper.Read(Payload(units: units)).Should().BeNull();
    }

    [Fact]
    public void Read_WithoutAnUploadTime_ReadsNothing()
    {
        CareLinkReservoirChangeMapper.Read(Payload(uploadedAt: 0)).Should().BeNull();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" ")]
    public void Read_WithoutAPumpSerial_ReadsNothing(string? serial)
    {
        CareLinkReservoirChangeMapper.Read(Payload(serial: serial)).Should().BeNull();
    }

    [Fact]
    public void Read_OfAStandaloneGuardian_ReadsNothing()
    {
        CareLinkReservoirChangeMapper.Read(Payload(family: "GUARDIAN")).Should().BeNull();
    }

    [Fact]
    public void IsNewer_IsFalseForTheSameUpload_SoAPumpThatHasNotUploadedSaysNothingNew()
    {
        CareLinkReservoirChangeMapper.IsNewer(At(12, 0), At(300, 0)).Should().BeFalse();
        CareLinkReservoirChangeMapper.IsNewer(At(12, 5), At(300, 0)).Should().BeFalse();
        CareLinkReservoirChangeMapper.IsNewer(At(12, 0), At(300, 5)).Should().BeTrue();
        CareLinkReservoirChangeMapper.IsNewer(null, At(300, 0)).Should().BeTrue();
    }

    [Fact]
    public void IsNewer_IsTrueForAnotherPump_WhateverItsUploadTime()
    {
        CareLinkReservoirChangeMapper.IsNewer(At(12, 5, "PUMP-A"), At(300, 0, "PUMP-B")).Should().BeTrue();
    }

    [Theory]
    [InlineData(100, 5, Pump, false)]
    [InlineData(99, 5, Pump, true)]
    [InlineData(100, 30, Pump, true)]
    [InlineData(100, 5, "PUMP-B", true)]
    public void ShouldRemember_ReplacesTheReadingWhenTheLevelMovedThePumpChangedOrTheReadingIsOld(
        double units, long minutesLater, string pump, bool expected)
    {
        CareLinkReservoirChangeMapper.ShouldRemember(At(100, 0), At(units, minutesLater, pump)).Should().Be(expected);
    }
}
