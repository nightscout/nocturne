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
}
