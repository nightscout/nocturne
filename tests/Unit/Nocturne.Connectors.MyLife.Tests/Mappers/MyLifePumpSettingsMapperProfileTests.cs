using FluentAssertions;
using Nocturne.Connectors.MyLife.Mappers;
using Nocturne.Connectors.MyLife.Models;
using Xunit;

namespace Nocturne.Connectors.MyLife.Tests.Mappers;

public class MyLifePumpSettingsMapperProfileTests
{
    private static MyLifeBasalProgram Program(string name) => new()
    {
        BasalProgramName = name,
        BasalProgramEntries = [new MyLifeBasalProgramEntry { Hour = 0, Minute = 0, BasalRateUnitsPerHour = "1.0" }],
    };

    [Fact]
    public void MapToProfiles_SendsEveryBasalProgramOfAReadoutInTheOneDocumentUnderTheReadoutId()
    {
        var readout = new MyLifePumpSettingsReadout
        {
            Id = "readout-1",
            UploadDateTime = new DateTimeOffset(2026, 4, 1, 10, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds() * 10_000,
            ActiveBasalProgramName = "Weekend",
            BasalPrograms = [Program("Weekday"), Program("Weekend"), Program("Sick")],
        };

        var profile = MyLifePumpSettingsMapper.MapToProfiles([readout]).Should().ContainSingle().Subject;

        profile.Id.Should().Be("readout-1");
        profile.Store.Keys.Should().BeEquivalentTo("Weekday", "Weekend", "Sick");
        profile.DefaultProfile.Should().Be("Weekend");
    }

    [Theory]
    [InlineData("")]
    [InlineData("Gone")]
    [InlineData(null)]
    public void MapToProfiles_WithNoActiveProgramInTheReadout_KeepsThemAllAndNamesOneOfThemAsDefault(string? active)
    {
        var readout = new MyLifePumpSettingsReadout { ActiveBasalProgramName = active, BasalPrograms = [Program("B"), Program("A")] };

        var profile = MyLifePumpSettingsMapper.MapToProfiles([readout]).Should().ContainSingle().Subject;

        profile.Store.Keys.Should().BeEquivalentTo("A", "B");
        profile.Store.Should().ContainKey(profile.DefaultProfile);
    }

    [Fact]
    public void MapToProfiles_AReadoutOrProgramWithNothingInItLeavesTheOthers()
    {
        var readouts = MyLifeArchives.Readouts(
            """
            [{"Id":"empty"},
             {"Id":"r","ActiveBasalProgramName":"A","BasalPrograms":[
               {"BasalProgramName":null,"BasalProgramEntries":[{"Hour":0,"Minute":0,"BasalRateUnitsPerHour":"0.5"}]},
               {"BasalProgramName":"B"},
               {"BasalProgramName":"A","BasalProgramEntries":[{"Hour":0,"Minute":0,"BasalRateUnitsPerHour":"0.8"}]}]}]
            """);

        var profile = MyLifePumpSettingsMapper.MapToProfiles(readouts).Should().ContainSingle().Subject;

        profile.Id.Should().Be("r");
        profile.Store.Keys.Should().BeEquivalentTo("A", "B");
        profile.Store["A"].Basal!.Select(e => e.Value).Should().Equal(0.8);
    }

    [Fact]
    public void MapToProfiles_KeepsTheStartOfEachSegmentAndDatesTheDocumentByItsUpload()
    {
        var upload = MyLifeArchives.Ticks(new DateTime(2026, 4, 1, 10, 0, 0, DateTimeKind.Utc));
        var readouts = MyLifeArchives.Readouts(
            $$"""
            [{"Id":"r","UploadDateTime":{{upload}},"LastEditTimeStamp":{{upload - 36_000_000_000}},"ActiveBasalProgramName":"A",
              "BasalPrograms":[{"BasalProgramName":"A","BasalProgramEntries":[
                {"Hour":0,"Minute":0,"BasalRateUnitsPerHour":"0.8"},
                {"Hour":6,"Minute":30,"BasalRateUnitsPerHour":"1.05"},
                {"Hour":22,"Minute":15,"BasalRateUnitsPerHour":"0.65"}]}]}]
            """);

        var profile = MyLifePumpSettingsMapper.MapToProfiles(readouts).Should().ContainSingle().Subject;

        profile.Store["A"].Basal!.Select(e => (e.Time, e.TimeAsSeconds, e.Value))
            .Should().Equal(("00:00", 0, 0.8), ("06:30", 23_400, 1.05), ("22:15", 80_100, 0.65));
        profile.StartDate.Should().Be("2026-04-01T10:00:00.000Z");
        profile.Mills.Should().Be(upload / 10_000);
        profile.Units.Should().Be("mg/dL");
        profile.IsExternallyManaged.Should().BeTrue();
    }
}
