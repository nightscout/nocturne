using System.Text.Json;
using FluentAssertions;
using Nocturne.Core.Models.Configuration;
using Xunit;

namespace Nocturne.Core.Models.Tests;

[Trait("Category", "Unit")]
public class ChartOptionsTests
{
    private static readonly ChartOptionsDto Served = new();

    private static string Wire<T>(T value) where T : struct, Enum =>
        JsonSerializer.Serialize(value).Trim('"');

    [Fact]
    public void The_prediction_modes_are_the_ones_a_preference_and_a_clock_chart_accept()
    {
        var served = Enum.GetValues<PredictionDisplayMode>().Select(Wire).ToList();

        served.Should().BeEquivalentTo(UserDisplayPreferences.AllowedPredictionModes);
        foreach (var mode in served)
        {
            new UserDisplayPreferences { Prediction = new() { DisplayMode = mode } }.Validate().Should().BeNull(mode);
            new ClockChartConfig { PredictionDisplayMode = mode }.Validate().Should().BeNull(mode);
        }
    }

    [Fact]
    public void The_color_modes_are_the_ones_a_preference_and_a_clock_chart_accept()
    {
        var served = Enum.GetValues<ChartColorMode>().Select(Wire).ToList();

        served.Should().BeEquivalentTo(UserDisplayPreferences.AllowedColorModes);
        foreach (var mode in served)
        {
            new UserDisplayPreferences { Chart = new() { LineColorMode = mode, PointColorMode = mode } }.Validate().Should().BeNull(mode);
            new ClockChartConfig { LineColorMode = mode }.Validate().Should().BeNull(mode);
        }
    }

    [Fact]
    public void The_wire_names_are_the_strings_saved_preferences_and_faces_hold()
    {
        Enum.GetValues<PredictionDisplayMode>().Select(Wire).Should().Equal("cone", "lines", "main", "iob", "zt", "uam", "cob");
        Enum.GetValues<ChartColorMode>().Select(Wire).Should().Equal("continuous", "threshold", "single");
        Enum.GetValues<ChartAreaMode>().Select(Wire).Should().Equal("off", "full", "baseline", "deviation");
    }

    [Fact]
    public void The_area_modes_are_the_ones_a_preference_accepts()
    {
        var served = Enum.GetValues<ChartAreaMode>().Select(Wire).ToList();

        served.Should().BeEquivalentTo(UserDisplayPreferences.AllowedAreaModes);
        foreach (var mode in served)
            new UserDisplayPreferences { Chart = new() { AreaMode = mode } }.Validate().Should().BeNull(mode);
    }

    [Fact]
    public void The_served_defaults_are_the_ones_a_clock_element_draws_with_no_config()
    {
        Served.DefaultHours.Should().Be(3).And.Be(ClockElement.DefaultHours);
        Served.DefaultMinutesAhead.Should().Be(30).And.Be(ClockElement.DefaultMinutesAhead);
        Served.ChartDefaults.Should().BeEquivalentTo(new ClockChartConfig());
        Served.ChartDefaults.PredictionMinutes.Should().Be(30);
        Served.ChartDefaults.PredictionDisplayMode.Should().Be("cone");
        Served.ChartDefaults.LineColorMode.Should().Be("continuous");
        Served.ChartDefaults.LineColor.Should().Be("#22c55e");
        Served.ChartDefaults.Validate().Should().BeNull();
        Served.Hours.Should().Contain(Served.DefaultHours);
        Served.MinutesAhead.Should().Contain(Served.DefaultMinutesAhead);
        Served.PredictionMinutes.Should().Contain(Served.ChartDefaults.PredictionMinutes);
    }

    [Fact]
    public void The_served_numbers_are_the_ones_a_clock_element_accepts()
    {
        foreach (var hours in Served.Hours)
            new ClockElement { Type = "chart", Hours = hours }.Validate().Should().BeNull($"{hours} hours");
        foreach (var minutes in Served.PredictionMinutes)
            new ClockChartConfig { PredictionMinutes = minutes }.Validate().Should().BeNull($"{minutes} minutes");
        foreach (var minutes in Served.MinutesAhead)
            new ClockElement { Type = "forecast", MinutesAhead = minutes }.Validate().Should().BeNull($"{minutes} minutes ahead");
    }

    [Fact]
    public void A_clock_chart_names_the_field_and_the_offered_minutes_it_refuses()
    {
        new ClockChartConfig { PredictionMinutes = 45 }.Validate()
            .Should().Be("predictionMinutes: must be one of 15, 30, 60, 120, 180, 240");
    }

    [Fact]
    public void A_number_the_server_does_not_serve_is_refused()
    {
        new ClockElement { Type = "chart", Hours = Served.Hours.Max() + 1 }.Validate().Should().NotBeNull();
        new ClockChartConfig { PredictionMinutes = Served.PredictionMinutes.Max() + 1 }.Validate().Should().NotBeNull();
        new ClockElement { Type = "forecast", MinutesAhead = Served.MinutesAhead.Max() + 1 }.Validate().Should().NotBeNull();
    }
}
