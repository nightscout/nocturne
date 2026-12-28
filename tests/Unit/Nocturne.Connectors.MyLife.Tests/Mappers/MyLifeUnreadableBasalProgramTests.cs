using FluentAssertions;
using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.MyLife.Mappers;
using Nocturne.Connectors.MyLife.Models;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Connectors;
using Nocturne.Core.Models.V4;
using Xunit;

namespace Nocturne.Connectors.MyLife.Tests.Mappers;

/// <summary>
/// A basal program with a rate that cannot be read is left out whole: its last version that was read whole stays in
/// use, and no other program becomes the default.
/// </summary>
[Trait("Category", "Unit")]
public class MyLifeUnreadableBasalProgramTests
{
    private static readonly DateTime Start = new(2026, 4, 1, 10, 0, 0, DateTimeKind.Utc);

    private static MyLifeBasalProgram Program(string name, params string?[] rates) => new()
    {
        BasalProgramName = name,
        BasalProgramEntries =
            [.. rates.Select((rate, hour) => new MyLifeBasalProgramEntry { Hour = hour, BasalRateUnitsPerHour = rate })],
    };

    private static MyLifePumpSettingsReadout Readout(int day, string active, params MyLifeBasalProgram[] programs) => new()
    {
        Id = $"readout-{day}",
        UploadDateTime = new DateTimeOffset(Start.AddDays(day)).ToUnixTimeMilliseconds() * 10_000,
        DeviceSerialNumber = "pump-1",
        ActiveBasalProgramName = active,
        BasalPrograms = [.. programs],
    };

    private static BasalSchedule Stored(int day, string name, params double[] rates) => new()
    {
        LegacyId = LegacyIdCase.DocumentKey($"readout-{day}", name),
        Timestamp = Start.AddDays(day),
        ProfileName = name,
        Entries = [.. rates.Select((rate, hour) => new ScheduleEntry { Time = $"{hour:D2}:00", TimeAsSeconds = hour * 3600, Value = rate })],
    };

    private static (Profile Last, List<UnreadableBasalProgram> Unreadable) Map(
        IReadOnlyList<MyLifePumpSettingsReadout> readouts, params BasalSchedule[] stored)
    {
        var unreadable = new List<UnreadRecord>();
        var last = MyLifePumpSettingsMapper.MapToProfiles(readouts, stored, unreadable)[^1];
        return (last, [.. unreadable.Select(r => new UnreadableBasalProgram(r.Name!, r.KeepsEarlierVersion, r.IsActive))]);
    }

    private static IEnumerable<double>? Rates(Profile profile, string name) =>
        profile.Store.GetValueOrDefault(name)?.Basal!.Select(entry => entry.Value);

    [Theory]
    [InlineData("1.234,5")]
    [InlineData("-0.5")]
    [InlineData("")]
    [InlineData(null)]
    public void TheVersionOfAnEarlierReadoutStaysInUseAndTheDefault(string? rate)
    {
        var (last, unreadable) = Map(
        [
            Readout(0, "Day", Program("Day", "0.8", "0.9"), Program("Sick", "1.5")),
            Readout(1, "Day", Program("Sick", "1.6"), Program("Day", "0.7", rate)),
        ]);

        last.DefaultProfile.Should().Be("Day");
        Rates(last, "Day").Should().Equal(0.8, 0.9);
        Rates(last, "Sick").Should().Equal(1.6);
        unreadable.Should().Equal(new UnreadableBasalProgram("Day", true, true));
    }

    [Fact]
    public void TheNewestOfTheEarlierVersionsIsTaken_AndNoLaterOne()
    {
        var broken = Readout(2, "Day", Program("Day", "x"));
        MyLifePumpSettingsReadout[] readouts =
        [
            Readout(3, "Day", Program("Day", "0.3")), broken, Readout(1, "Day", Program("Day", "0.2")), Readout(0, "Day", Program("Day", "0.1")),
        ];
        var unreadable = new List<UnreadRecord>();

        var profile = MyLifePumpSettingsMapper.MapToProfiles(readouts, [], unreadable).Single(p => p.Id == broken.Id);

        Rates(profile, "Day").Should().Equal(0.2);
        unreadable.Should().BeEmpty("a later readout was read whole");
    }

    [Fact]
    public void AStoredVersionStaysInUse_WhenItsReadoutIsNotSentAgain() =>
        Map([Readout(1, "Day", Program("Day", "x"))], Stored(0, "Day", 0.8, 0.9)).Last.Store["Day"].Basal!
            .Select(entry => (entry.Time, entry.TimeAsSeconds, entry.Value))
            .Should().Equal(("00:00", 0, 0.8), ("01:00", 3600, 0.9));

    [Fact]
    public void AStoredVersionWithNoEntriesIsPassedOver() =>
        Rates(Map([Readout(2, "Day", Program("Day", "x"))], Stored(0, "Day", 0.8), Stored(1, "Day")).Last, "Day")
            .Should().Equal(0.8);

    [Fact]
    public void AStoredVersionWithASegmentOfZeroStaysInUse() =>
        Rates(Map([Readout(1, "Day", Program("Day", "x"))], Stored(0, "Day", 0, 0.8)).Last, "Day").Should().Equal(0, 0.8);

    [Fact]
    public void AStoredVersionWithANegativeRateIsNotTakenUpAgain()
    {
        var (last, unreadable) = Map([Readout(1, "Day", Program("Day", "x"))], Stored(0, "Day", 0.8, -0.5));

        Rates(last, "Day").Should().BeEmpty();
        unreadable.Should().Equal(new UnreadableBasalProgram("Day", false, true));
    }

    [Fact]
    public void TheNewestReadoutIsFoundByItsTimeAndNotByItsPlace() =>
        Map([Readout(1, "Day", Program("Day", "x")), Readout(0, "Day", Program("Day", "0.8"))])
            .Unreadable.Should().Equal(new UnreadableBasalProgram("Day", true, true));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("Renamed")]
    public void TheProgramThatBecomesTheDefaultCountsAsActive(string? named)
    {
        var (last, unreadable) = Map([Readout(0, named!, Program("Day", "x"), Program("Sick", "x"))]);

        last.DefaultProfile.Should().Be("Day");
        unreadable.Should().Equal(new UnreadableBasalProgram("Day", false, true), new UnreadableBasalProgram("Sick", false, false));
    }

    [Fact]
    public void ALaterReadoutWithoutProgramsLeavesTheProgramUnreadable()
    {
        MyLifePumpSettingsReadout[] readouts = [Readout(0, "Day", Program("Day", "x")), Readout(1, "Day")];
        var unreadable = new List<UnreadRecord>();

        MyLifePumpSettingsMapper.MapToProfiles(readouts, [], unreadable);

        unreadable.Should().ContainSingle().Which.Name.Should().Be("Day");
        MyLifePumpSettingsMapper.NewestWithPrograms([readouts[1]]).Should().BeNull();
    }

    [Fact]
    public void TheKeyHoldsNoRateNameOrSerial()
    {
        var unreadable = new List<UnreadRecord>();
        MyLifePumpSettingsMapper.MapToProfiles([Readout(0, "Day", Program("Day", "0.85", "x"))], [], unreadable);

        unreadable.Single().Key.Should().MatchRegex("^program:True:[0-9a-f]{64}$");
    }

    [Fact]
    public void AVersionStoredUnderTheSameReadoutStaysInUse() =>
        Rates(Map([Readout(1, "Day", Program("Day", "0.5", "x"))], Stored(1, "Day", 0.8, 0.9)).Last, "Day")
            .Should().Equal(0.8, 0.9);

    [Theory]
    [InlineData(new[] { "0.5", "x" }, new[] { 0.5 })]
    [InlineData(new[] { "0.5", "-1" }, new[] { 0.5, -1 })]
    [InlineData(new[] { "x" }, new double[0])]
    [InlineData(new[] { "0,8", "1,05", "" }, new[] { 8.0, 105 })]
    [InlineData(new[] { "0,8", "1.234,5" }, new[] { 8.0 })]
    [InlineData(new[] { "0,8", "1,05", "" }, new[] { 0.8, 1.05 })]
    [InlineData(new[] { "0,8", "1.5", "" }, new[] { 8.0, 1.5 })]
    [InlineData(new[] { "0,8", null }, new[] { 8.0 })]
    public void WhatWasOnceStoredOfAnUnreadableProgramIsNoVersionOfIt(string?[] rates, double[] once)
    {
        var (last, unreadable) = Map(
            [Readout(1, "Day", Program("Day", rates))], Stored(1, "Day", once), Stored(0, "Day", 0.8));

        Rates(last, "Day").Should().Equal(0.8);
        unreadable.Should().Equal(new UnreadableBasalProgram("Day", true, true));
    }

    [Fact]
    public void WhatWasOnceStoredWithoutASegmentInTheMiddleIsNoVersionOfTheProgram()
    {
        var once = Stored(1, "Day", 0.5, 0.6);
        once.Entries[1].TimeAsSeconds = 2 * 3600;

        Rates(Map([Readout(1, "Day", Program("Day", "0.5", "x", "0.6"))], once, Stored(0, "Day", 0.8)).Last, "Day")
            .Should().Equal(0.8);
    }

    [Theory]
    [InlineData(8)]
    [InlineData(0.5)]
    public void AStoredRowOfAReadoutThatIsReadNowGivesWayToWhatIsReadNow(double once) =>
        Rates(Map([Readout(0, "Day", Program("Day", "0,8")), Readout(1, "Day", Program("Day", "x"))], Stored(0, "Day", once)).Last, "Day")
            .Should().Equal(0.8);

    [Fact]
    public void AVersionWithNoEntriesIsPassedOver()
    {
        var (last, unreadable) = Map(
            [Readout(0, "Day", Program("Day", "0.8")), Readout(1, "Day", Program("Day")), Readout(2, "Day", Program("Day", "x"))]);

        Rates(last, "Day").Should().Equal(0.8);
        unreadable.Should().Equal(new UnreadableBasalProgram("Day", true, true));
    }

    [Fact]
    public void ACopyStoredByAnEarlierSyncGivesWayToANewerVersion() =>
        Rates(
            Map(
                [
                    Readout(1, "Day", Program("Day", "0.1")), Readout(3, "Day", Program("Day", "0.3")), Readout(5, "Day", Program("Day", "x")),
                ],
                Stored(5, "Day", 0.1)).Last, "Day")
            .Should().Equal(0.3);

    [Fact]
    public void ACopyOfAStoredVersionGivesWayToANewerVersion_InWhateverOrderTheRowsAreRead() =>
        Rates(
            Map(
                [Readout(3, "Day", Program("Day", "0.3")), Readout(5, "Day", Program("Day", "x"))],
                Stored(5, "Day", 0.1, 0.2), Stored(1, "Day", 0.1, 0.2)).Last, "Day")
            .Should().Equal(0.3);

    [Fact]
    public void AVersionStoredWholeAfterACopyOfAnOlderOneIsTaken() =>
        Rates(
            Map(
                [
                    Readout(0, "Day", Program("Day", "0.1")), Readout(1, "Day", Program("Day", "x")), Readout(2, "Day", Program("Day", "x")),
                ],
                Stored(0, "Day", 0.1), Stored(1, "Day", 0.1), Stored(2, "Day", 0.8)).Last, "Day")
            .Should().Equal(0.8);

    [Theory]
    [InlineData(0, "Night", "pump-1")]
    [InlineData(3, "Day", "pump-1")]
    [InlineData(0, "Day", "pump-2")]
    public void AStoredVersionIsNoCopyOfAnotherProgramALaterReadoutOrAnotherPump(int day, string name, string pump)
    {
        var same = Readout(day, name, Program(name, "0.8"));
        same.DeviceSerialNumber = pump;
        var broken = Readout(1, "Day", Program("Day", "x"));

        var profile = MyLifePumpSettingsMapper.MapToProfiles([same, broken], [Stored(1, "Day", 0.8)]).Single(p => p.Id == broken.Id);

        Rates(profile, "Day").Should().Equal(0.8);
    }

    [Theory]
    [InlineData("pump-2")]
    [InlineData(null)]
    public void TheStoredVersionOfAnotherPumpIsNotTaken(string? serialNumber)
    {
        var other = Readout(0, "Day", Program("Day", "x"));
        other.DeviceSerialNumber = serialNumber;

        Rates(Map([other, Readout(1, "Day", Program("Day", "x"))], Stored(0, "Day", 2.5)).Last, "Day").Should().BeEmpty();
    }

    [Fact]
    public void AProgramThatTheNewestReadoutDoesNotHoldIsNotNamed() =>
        Map([Readout(0, "Day", Program("Old", "x"), Program("Day", "0.8")), Readout(1, "Day", Program("Day", "0.8"))])
            .Unreadable.Should().BeEmpty();

    [Fact]
    public void TheActiveProgramWithNoEarlierVersionIsTheDefaultWithNoRate()
    {
        var (last, unreadable) = Map([Readout(0, "Day", Program("Sick", "1.5"), Program("Day", "0.7", "x"))]);

        last.DefaultProfile.Should().Be("Day");
        Rates(last, "Day").Should().BeEmpty();
        unreadable.Should().Equal(new UnreadableBasalProgram("Day", false, true));
    }

    [Fact]
    public void AnotherProgramWithNoEarlierVersionIsNotStored()
    {
        var (last, unreadable) = Map([Readout(0, "Day", Program("Sick", "1.5", "x"), Program("Day", "0.7"))]);

        last.Store.Keys.Should().Equal("Day");
        last.DefaultProfile.Should().Be("Day");
        unreadable.Should().Equal(new UnreadableBasalProgram("Sick", false, false));
    }

    [Fact]
    public void TheVersionOfAnotherPumpIsNotTaken()
    {
        var other = Readout(0, "Day", Program("Day", "2.5"));
        other.DeviceSerialNumber = "pump-2";

        var (last, _) = Map([other, Readout(1, "Day", Program("Day", "x"))], Stored(0, "Day", 2.5));

        Rates(last, "Day").Should().BeEmpty();
    }

    [Fact]
    public void AProgramWithNoEntriesIsNotCalledUnreadable()
    {
        var (last, unreadable) = Map([Readout(0, "Day", Program("Day", "0.7"), Program("Empty"))]);

        last.Store.Keys.Should().Equal("Day", "Empty");
        unreadable.Should().BeEmpty();
    }
}
