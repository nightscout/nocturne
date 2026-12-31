using FluentAssertions;
using Nocturne.Connectors.CareLink.Mappers;
using Nocturne.Connectors.CareLink.Models;
using Nocturne.Core.Models;
using Xunit;

namespace Nocturne.Connectors.CareLink.Tests.Mappers;

public class CareLinkLevelRiseTests
{
    private const long Start = 1767261600000;
    private const long Minute = 60_000;
    private const string Pump = "NG1234567H";

    private static readonly CareLinkLevelRise Reservoir = CareLinkLevelRise.Reservoir;
    private static readonly CareLinkLevelRise Battery = CareLinkLevelRise.PumpBattery;

    private static CareLinkLevelRise Spec(string name) => name switch
    {
        nameof(Reservoir) => Reservoir,
        nameof(Battery) => Battery,
        _ => throw new ArgumentOutOfRangeException(nameof(name)),
    };

    private static CareLinkLevelReading At(double level, long minutesAfterStart, string pump = Pump) =>
        new(level, Start + minutesAfterStart * Minute, pump);

    private static CareLinkData Payload(
        double? units = 150, int? batteryPercent = 50, long uploadedAt = Start, string? serial = Pump,
        string? family = "BLE") => new()
    {
        ReservoirRemainingUnits = units,
        MedicalDeviceBatteryLevelPercent = batteryPercent,
        LastMedicalDeviceDataUpdateServerTime = uploadedAt,
        MedicalDeviceSerialNumber = serial,
        MedicalDeviceFamily = family,
    };

    /// <summary>
    /// The earlier reading's time is the one that stays put when the change is offered again, and
    /// it errs toward an older reservoir.
    /// </summary>
    [Fact]
    public void Map_WhenTheReservoirLevelRises_RecordsAChangeDatedAtTheEarlierReading()
    {
        var change = Reservoir.Map(At(12.5, 0), At(300, 5), "BLE");

        change.Should().NotBeNull();
        change!.EventType.Should().Be(DeviceEventType.ReservoirChange);
        change.IsInferred.Should().BeTrue();
        change.Mills.Should().Be(Start);
        change.LatestPossibleMills.Should().Be(Start + 5 * Minute);
        change.Device.Should().Be("CareLink BLE");
        change.Notes.Should().BeNull();
        change.SyncIdentifier.Should().Be(change.LegacyId);
    }

    [Theory]
    [InlineData(100, 95)]
    [InlineData(100, 100)]
    [InlineData(100, 109.9)]
    public void Map_WhenTheReservoirLevelDoesNotRiseByTheMinimum_RecordsNothing(double before, double after)
    {
        Reservoir.Map(At(before, 0), At(after, 5), "BLE").Should().BeNull();
    }

    /// <summary>The captured swap of <see cref="CareLinkLevelRise.MinimumRisePercent"/>.</summary>
    [Fact]
    public void Map_WhenTheBatteryJumpsAsTheCapturedSwapDid_RecordsAChangeDatedAtTheEarlierReading()
    {
        var change = Battery.Map(At(50, 0), At(100, 4), "BLE");

        change.Should().NotBeNull();
        change!.EventType.Should().Be(DeviceEventType.PumpBatteryChange);
        change.IsInferred.Should().BeTrue();
        change.Mills.Should().Be(Start);
        change.LatestPossibleMills.Should().Be(Start + 4 * Minute);
        change.Device.Should().Be("CareLink BLE");
        change.Notes.Should().BeNull();
        change.SyncIdentifier.Should().Be(change.LegacyId);
    }

    /// <summary>
    /// A rise under 40 points, such as an alkaline cell recovering at rest, or a rise that ends below
    /// 90%, reads as no swap.
    /// </summary>
    [Theory]
    [InlineData(75, 100)]
    [InlineData(50, 85)]
    [InlineData(60, 95)]
    [InlineData(45, 89)]
    [InlineData(100, 100)]
    public void Map_WhenTheBatteryRiseIsTooSmallOrEndsTooLow_RecordsNothing(double before, double after)
    {
        Battery.Map(At(before, 0), At(after, 4), "BLE").Should().BeNull();
    }

    [Theory]
    [InlineData(50, 90)]
    [InlineData(10, 95)]
    public void Map_WhenTheBatteryRisesByTheMinimumToTheMinimumLevel_RecordsAChange(double before, double after)
    {
        Battery.Map(At(before, 0), At(after, 4), "BLE").Should().NotBeNull();
    }

    [Theory]
    [InlineData(nameof(Reservoir))]
    [InlineData(nameof(Battery))]
    public void Map_WithNoEarlierReading_RecordsNothing(string spec)
    {
        Spec(spec).Map(null, At(100, 0), "BLE").Should().BeNull();
    }

    [Theory]
    [InlineData(nameof(Reservoir))]
    [InlineData(nameof(Battery))]
    public void Map_WhenTheReadingsAreOfDifferentPumps_RecordsNothing(string spec)
    {
        Spec(spec).Map(At(40, 0, "PUMP-A"), At(100, 5, "PUMP-B"), "BLE").Should().BeNull();
    }

    [Theory]
    [InlineData(nameof(Reservoir), 60, true)]
    [InlineData(nameof(Reservoir), 61, false)]
    [InlineData(nameof(Battery), 60, true)]
    [InlineData(nameof(Battery), 61, false)]
    public void Map_RecordsARiseOnlyWhenTheReadingsAreCloseEnoughToDateIt(string spec, long minutesApart, bool expected)
    {
        var change = Spec(spec).Map(At(12, 0), At(100, minutesApart), "BLE");

        (change is not null).Should().Be(expected);
    }

    [Theory]
    [InlineData(nameof(Reservoir))]
    [InlineData(nameof(Battery))]
    public void Map_OfferedAgainFromALaterReading_IsTheSameRecordAtTheSameTime(string spec)
    {
        var first = Spec(spec).Map(At(12, 0), At(100, 5), "BLE")!;
        var offeredAgain = Spec(spec).Map(At(12, 0), At(99, 10), "BLE")!;

        offeredAgain.SyncIdentifier.Should().Be(first.SyncIdentifier);
        offeredAgain.Mills.Should().Be(first.Mills);
    }

    [Fact]
    public void Map_GivesTheTwoSpecsDifferentKeysForTheSameReading()
    {
        var reservoir = Reservoir.Map(At(12, 0), At(100, 5), "BLE")!;
        var battery = Battery.Map(At(12, 0), At(100, 5), "BLE")!;

        battery.SyncIdentifier.Should().NotBe(reservoir.SyncIdentifier);
    }

    [Fact]
    public void Read_TakesEachLevelAsOfThePumpsLastUpload()
    {
        var data = Payload(units: 150, batteryPercent: 50);
        data.CurrentServerTime = Start + 30 * Minute;

        Reservoir.Read(data).Should().Be(new CareLinkLevelReading(150, Start, Pump));
        Battery.Read(data).Should().Be(new CareLinkLevelReading(50, Start, Pump));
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
        Reservoir.Read(Payload(units: units)).Should().BeNull();
    }

    [Theory]
    [InlineData(null)]
    [InlineData(-1)]
    [InlineData(101)]
    [InlineData(255)]
    public void Read_WithABatteryLevelOutsideAPercentage_ReadsNothing(int? percent)
    {
        Battery.Read(Payload(batteryPercent: percent)).Should().BeNull();
    }

    [Fact]
    public void Read_OfAnEmptyBattery_IsAReading()
    {
        Battery.Read(Payload(batteryPercent: 0)).Should().Be(new CareLinkLevelReading(0, Start, Pump));
    }

    [Theory]
    [InlineData(nameof(Reservoir))]
    [InlineData(nameof(Battery))]
    public void Read_WithoutAnUploadTime_ReadsNothing(string spec)
    {
        Spec(spec).Read(Payload(uploadedAt: 0)).Should().BeNull();
    }

    [Theory]
    [InlineData(nameof(Reservoir), null)]
    [InlineData(nameof(Reservoir), "")]
    [InlineData(nameof(Reservoir), " ")]
    [InlineData(nameof(Battery), null)]
    [InlineData(nameof(Battery), "")]
    [InlineData(nameof(Battery), " ")]
    public void Read_WithoutAPumpSerial_ReadsNothing(string spec, string? serial)
    {
        Spec(spec).Read(Payload(serial: serial)).Should().BeNull();
    }

    [Theory]
    [InlineData(nameof(Reservoir))]
    [InlineData(nameof(Battery))]
    public void Read_OfAStandaloneGuardian_ReadsNothing(string spec)
    {
        Spec(spec).Read(Payload(family: "GUARDIAN")).Should().BeNull();
    }

    [Fact]
    public void IsNewer_IsFalseForTheSameUpload_SoAPumpThatHasNotUploadedSaysNothingNew()
    {
        Reservoir.IsNewer(At(12, 0), At(300, 0)).Should().BeFalse();
        Reservoir.IsNewer(At(12, 5), At(300, 0)).Should().BeFalse();
        Reservoir.IsNewer(At(12, 0), At(300, 5)).Should().BeTrue();
        Reservoir.IsNewer(null, At(300, 0)).Should().BeTrue();
    }

    [Fact]
    public void IsNewer_IsTrueForAnotherPump_WhateverItsUploadTime()
    {
        Reservoir.IsNewer(At(12, 5, "PUMP-A"), At(300, 0, "PUMP-B")).Should().BeTrue();
    }

    [Theory]
    [InlineData(100, 5, Pump, false)]
    [InlineData(99, 5, Pump, true)]
    [InlineData(100, 30, Pump, true)]
    [InlineData(100, 5, "PUMP-B", true)]
    public void Next_ReplacesTheReadingWhenTheLevelMovedThePumpChangedOrTheReadingIsOld(
        double level, long minutesLater, string pump, bool expected)
    {
        var current = At(level, minutesLater, pump);

        Reservoir.Next(At(100, 0), current).Should().Be(expected ? current : null);
    }

    [Fact]
    public void Next_CarriesTheLevelBeforeARunOfZeros()
    {
        var first = Battery.Next(At(25, 0), At(0, 5))!;
        var later = Battery.Next(first, At(0, 35))!;

        first.LastLevelAboveZero.Should().Be(25);
        later.Should().Be(At(0, 35) with { LevelBeforeZero = 25 });
        Battery.Next(later, At(50, 40)).Should().Be(At(50, 40), "a level above zero needs none before it");
    }
}
