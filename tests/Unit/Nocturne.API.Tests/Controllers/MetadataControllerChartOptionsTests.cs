using Microsoft.AspNetCore.Mvc;
using Nocturne.API.Controllers;
using Nocturne.Core.Models.Configuration;

namespace Nocturne.API.Tests.Controllers;

[Trait("Category", "Unit")]
public class MetadataControllerChartOptionsTests
{
    [Fact]
    public void GetChartOptions_ServesTheNumbersAClockElementAccepts()
    {
        var options = new MetadataController().GetChartOptions()
            .Result.Should().BeOfType<OkObjectResult>()
            .Which.Value.Should().BeOfType<ChartOptionsDto>().Subject;

        options.Hours.Should().Equal(ClockElement.OfferedHours);
        options.MinutesAhead.Should().Equal(ClockElement.OfferedMinutesAhead);
        options.PredictionMinutes.Should().Equal(ClockElement.OfferedPredictionMinutes);
    }

    [Fact]
    public void GetChartOptions_ServesTheDefaultsAClockElementDrawsWhenItNamesNone()
    {
        var options = new MetadataController().GetChartOptions()
            .Result.Should().BeOfType<OkObjectResult>()
            .Which.Value.Should().BeOfType<ChartOptionsDto>().Subject;

        options.DefaultHours.Should().Be(ClockElement.DefaultHours);
        options.DefaultMinutesAhead.Should().Be(ClockElement.DefaultMinutesAhead);
        options.ChartDefaults.Should().BeEquivalentTo(new ClockChartConfig());
    }

    [Fact]
    public void GetChartModes_ListsEveryModeOfEveryEnum()
    {
        var modes = new MetadataController().GetChartModes()
            .Result.Should().BeOfType<OkObjectResult>()
            .Which.Value.Should().BeOfType<ChartModesMetadata>().Subject;

        modes.PredictionDisplayModes.Should().Equal(Enum.GetValues<PredictionDisplayMode>());
        modes.ColorModes.Should().Equal(Enum.GetValues<ChartColorMode>());
        modes.AreaModes.Should().Equal(Enum.GetValues<ChartAreaMode>());
    }

    [Fact]
    public void GetAlarmVibrationPatterns_ListsEveryPattern()
    {
        var patterns = new MetadataController().GetAlarmVibrationPatterns()
            .Result.Should().BeOfType<OkObjectResult>()
            .Which.Value.Should().BeOfType<AlarmVibrationPatternsMetadata>().Subject;

        patterns.Patterns.Should().Equal(Enum.GetValues<AlarmVibrationPattern>());
    }
}
