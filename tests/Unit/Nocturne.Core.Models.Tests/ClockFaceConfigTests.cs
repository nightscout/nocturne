using System.Text.Json;
using FluentAssertions;
using Nocturne.Core.Models.Configuration;
using Xunit;

namespace Nocturne.Core.Models.Tests;

[Trait("Category", "Unit")]
public class ClockFaceConfigTests
{
    private static readonly JsonSerializerOptions StorageOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    [Fact]
    public void A_face_saved_before_units_existed_reads_as_mgdl_and_12_hour()
    {
        const string stored = """
            {
              "rows": [{ "elements": [{ "type": "sg", "size": 40 }] }],
              "settings": { "bgColor": true, "staleMinutes": 20 }
            }
            """;

        var config = JsonSerializer.Deserialize<ClockFaceConfig>(stored, StorageOptions)!;

        config.Settings.GlucoseUnits.Should().Be("mg/dl");
        config.Settings.TimeFormat.Should().Be("12");
        config.Settings.StaleMinutes.Should().Be(20);
        config.Validate().Should().BeNull();
    }

    [Fact]
    public void A_face_with_no_settings_reads_as_mgdl_and_12_hour()
    {
        var config = JsonSerializer.Deserialize<ClockFaceConfig>("""{ "rows": [] }""", StorageOptions)!;

        config.Settings.GlucoseUnits.Should().Be("mg/dl");
        config.Settings.TimeFormat.Should().Be("12");
    }

    [Fact]
    public void A_stale_per_element_time_format_loads_and_is_dropped_on_the_next_save()
    {
        const string stored = """
            {
              "rows": [{ "elements": [{ "type": "time", "format": "24h" }] }],
              "settings": { "glucoseUnits": "mmol", "timeFormat": "12" }
            }
            """;

        var config = JsonSerializer.Deserialize<ClockFaceConfig>(stored, StorageOptions)!;

        config.Rows.Single().Elements.Single().Type.Should().Be("time");
        config.Settings.TimeFormat.Should().Be("12");
        JsonSerializer.Serialize(config, StorageOptions).Should().NotContain("\"format\"");
    }

    [Theory]
    [InlineData("mmol/L", "24", "settings.glucoseUnits")]
    [InlineData("mmol", "24h", "settings.timeFormat")]
    public void An_invalid_unit_or_time_format_is_refused(string units, string timeFormat, string field)
    {
        var config = new ClockFaceConfig
        {
            Settings = new ClockSettings { GlucoseUnits = units, TimeFormat = timeFormat },
        };

        config.Validate().Should().StartWith(field);
    }

    [Fact]
    public void A_starter_face_takes_its_creators_units_and_time_format()
    {
        var config = ClockFaceConfig.Starter(new UserDisplayPreferences { GlucoseUnits = "mmol", TimeFormat = "24" });

        config.Settings.GlucoseUnits.Should().Be("mmol");
        config.Settings.TimeFormat.Should().Be("24");
        config.Validate().Should().BeNull();
    }

    [Fact]
    public void A_starter_face_for_a_creator_with_no_preferences_is_mgdl_and_12_hour()
    {
        var config = ClockFaceConfig.Starter(new UserDisplayPreferences());

        config.Settings.GlucoseUnits.Should().Be("mg/dl");
        config.Settings.TimeFormat.Should().Be("12");
    }

    [Fact]
    public void A_starter_face_ignores_a_stored_preference_outside_the_allowed_set()
    {
        var config = ClockFaceConfig.Starter(new UserDisplayPreferences { GlucoseUnits = "mmol/L", TimeFormat = "24h" });

        config.Validate().Should().BeNull();
        config.Settings.GlucoseUnits.Should().Be("mg/dl");
        config.Settings.TimeFormat.Should().Be("12");
    }

    [Fact]
    public void A_starter_face_shows_glucose_trend_delta_and_age()
    {
        var rows = ClockFaceConfig.Starter(new UserDisplayPreferences()).Rows
            .Select(r => r.Elements.Select(e => e.Type).ToArray());

        rows.Should().BeEquivalentTo(
            new[] { new[] { "sg", "arrow" }, new[] { "delta" }, new[] { "age" } },
            o => o.WithStrictOrdering());
    }

    [Fact]
    public void Each_starter_face_is_a_fresh_copy()
    {
        var first = ClockFaceConfig.Starter(new UserDisplayPreferences());
        first.Rows.Clear();
        first.Settings.StaleMinutes = 99;

        var second = ClockFaceConfig.Starter(new UserDisplayPreferences());
        second.Rows.Should().HaveCount(3);
        second.Settings.StaleMinutes.Should().Be(13);
    }

    [Fact]
    public void An_explicit_null_unit_is_refused()
    {
        var config = JsonSerializer.Deserialize<ClockFaceConfig>(
            """{ "settings": { "glucoseUnits": null } }""", StorageOptions)!;

        config.Validate().Should().StartWith("settings.glucoseUnits");
    }

    [Theory]
    [InlineData("summary", 2, null, "hours")]
    [InlineData("chart", 48, null, "hours")]
    [InlineData("forecast", null, 20, "minutesAhead")]
    public void A_value_the_editor_does_not_offer_is_refused(string type, int? hours, int? minutesAhead, string field)
    {
        var config = new ClockFaceConfig
        {
            Rows = [new ClockRow { Elements = [new ClockElement { Type = type, Hours = hours, MinutesAhead = minutesAhead }] }],
        };

        config.Validate().Should().StartWith($"{field}:");
    }

    [Theory]
    [InlineData("summary", 24, null)]
    [InlineData("chart", 1, null)]
    [InlineData("forecast", null, 60)]
    [InlineData("summary", null, null)]
    [InlineData("sg", 2, 20)]
    public void An_offered_or_unread_value_saves(string type, int? hours, int? minutesAhead)
    {
        var config = new ClockFaceConfig
        {
            Rows = [new ClockRow { Elements = [new ClockElement { Type = type, Hours = hours, MinutesAhead = minutesAhead }] }],
        };

        config.Validate().Should().BeNull();
    }

    private static ClockFaceConfig ChartFace(ClockChartConfig chart) => new()
    {
        Rows = [new ClockRow { Elements = [new ClockElement { Type = "chart", ChartConfig = chart }] }],
    };

    [Theory]
    [InlineData(45, "cone", "continuous", "#22c55e", "predictionMinutes")]
    [InlineData(30, "cloud", "continuous", "#22c55e", "predictionDisplayMode")]
    [InlineData(30, "cone", "rainbow", "#22c55e", "lineColorMode")]
    [InlineData(30, "cone", "single", "green", "lineColor")]
    [InlineData(30, "cone", "single", "#22c55", "lineColor")]
    public void A_chart_setting_outside_the_offered_values_is_refused(
        int minutes, string mode, string colorMode, string color, string field)
    {
        var chart = new ClockChartConfig
        {
            PredictionMinutes = minutes,
            PredictionDisplayMode = mode,
            LineColorMode = colorMode,
            LineColor = color,
        };

        ChartFace(chart).Validate().Should().StartWith($"{field}:");
    }

    [Theory]
    [InlineData(15, "lines", "single", "#FF00aa")]
    [InlineData(240, "cob", "threshold", "#000000")]
    public void An_offered_chart_setting_saves(int minutes, string mode, string colorMode, string color)
    {
        var chart = new ClockChartConfig
        {
            PredictionMinutes = minutes,
            PredictionDisplayMode = mode,
            LineColorMode = colorMode,
            LineColor = color,
        };

        ChartFace(chart).Validate().Should().BeNull();
    }

    [Theory]
    [InlineData("cone")]
    [InlineData("lines")]
    [InlineData("main")]
    [InlineData("iob")]
    [InlineData("zt")]
    [InlineData("uam")]
    [InlineData("cob")]
    public void Every_prediction_style_the_app_offers_saves(string mode) =>
        ChartFace(new ClockChartConfig { PredictionDisplayMode = mode }).Validate().Should().BeNull();

    [Theory]
    [InlineData("single")]
    [InlineData("threshold")]
    [InlineData("continuous")]
    public void Every_line_color_mode_the_app_offers_saves(string mode) =>
        ChartFace(new ClockChartConfig { LineColorMode = mode }).Validate().Should().BeNull();

    [Theory]
    [InlineData("""{ "lineColorMode": null }""", "lineColorMode:")]
    [InlineData("""{ "lineColor": null }""", "lineColor:")]
    public void An_explicit_null_line_setting_is_refused(string chartConfig, string field)
    {
        var face = JsonSerializer.Deserialize<ClockFaceConfig>(
            $$"""{ "rows": [{ "elements": [{ "type": "chart", "chartConfig": {{chartConfig}} }] }] }""",
            StorageOptions)!;

        face.Validate().Should().StartWith(field);
    }

    [Fact]
    public void The_first_chart_setting_outside_the_offered_values_is_the_one_named()
    {
        ChartFace(new ClockChartConfig { PredictionMinutes = 45, PredictionDisplayMode = "x", LineColorMode = "x", LineColor = "x" })
            .Validate().Should().StartWith("predictionMinutes");
        ChartFace(new ClockChartConfig { PredictionDisplayMode = "x", LineColorMode = "x", LineColor = "x" })
            .Validate().Should().StartWith("predictionDisplayMode");
        ChartFace(new ClockChartConfig { LineColorMode = "x", LineColor = "x" })
            .Validate().Should().StartWith("lineColorMode");
    }

    [Fact]
    public void A_refused_prediction_range_names_the_offered_minutes()
    {
        ChartFace(new ClockChartConfig { PredictionMinutes = 45 }).Validate()
            .Should().Be("predictionMinutes: must be one of 15, 30, 60, 120, 180, 240");
    }

    [Fact]
    public void A_chart_saved_without_the_settings_holds_the_app_defaults()
    {
        var face = JsonSerializer.Deserialize<ClockFaceConfig>(
            """{ "rows": [{ "elements": [{ "type": "chart", "chartConfig": { "showBolus": true } }] }] }""",
            StorageOptions)!;

        var chart = face.Rows.Single().Elements.Single().ChartConfig!;

        chart.PredictionMinutes.Should().Be(30);
        chart.PredictionDisplayMode.Should().Be("cone");
        chart.LineColorMode.Should().Be("continuous");
        chart.LineColor.Should().Be("#22c55e");
        face.Validate().Should().BeNull();
    }

    [Fact]
    public void An_explicit_null_chart_setting_is_refused_rather_than_thrown_on()
    {
        var face = JsonSerializer.Deserialize<ClockFaceConfig>(
            """{ "rows": [{ "elements": [{ "type": "chart", "chartConfig": { "predictionDisplayMode": null } }] }] }""",
            StorageOptions)!;

        face.Validate().Should().StartWith("predictionDisplayMode:");
    }

    [Fact]
    public void A_chart_setting_on_an_element_that_is_not_a_chart_is_not_read()
    {
        var config = new ClockFaceConfig
        {
            Rows = [new ClockRow { Elements = [new ClockElement { Type = "sg", ChartConfig = new ClockChartConfig { PredictionMinutes = 7 } }] }],
        };

        config.Validate().Should().BeNull();
    }

    [Fact]
    public void A_missing_row_list_or_element_is_refused_rather_than_thrown_on()
    {
        new ClockFaceConfig { Rows = null! }.Validate().Should().StartWith("rows:");
        new ClockFaceConfig { Rows = [null!] }.Validate().Should().StartWith("rows:");
        new ClockFaceConfig { Rows = [new ClockRow { Elements = null! }] }.Validate().Should().StartWith("rows:");
        new ClockFaceConfig { Rows = [new ClockRow { Elements = [null!] }] }.Validate().Should().StartWith("rows:");
    }

    [Fact]
    public void A_face_at_the_element_limit_is_valid_and_one_more_is_refused()
    {
        ConfigWith(rows: 10, elementsPerRow: ClockFaceConfig.MaxElements / 10).Validate().Should().BeNull();

        var over = ConfigWith(rows: 10, elementsPerRow: ClockFaceConfig.MaxElements / 10);
        over.Rows[0].Elements.Add(new ClockElement { Type = "sg" });

        over.Validate().Should().Be($"rows: a face holds at most {ClockFaceConfig.MaxElements} elements");
    }

    [Fact]
    public void A_face_past_the_row_limit_is_refused()
    {
        ConfigWith(rows: ClockFaceConfig.MaxRows + 1, elementsPerRow: 0).Validate()
            .Should().Be($"rows: a face holds at most {ClockFaceConfig.MaxRows} rows");
    }

    private static ClockFaceConfig ConfigWith(int rows, int elementsPerRow) => new()
    {
        Rows = Enumerable.Range(0, rows)
            .Select(_ => new ClockRow { Elements = Enumerable.Range(0, elementsPerRow).Select(_ => new ClockElement { Type = "sg" }).ToList() })
            .ToList(),
    };

    private static ClockFaceConfig WithThreshold(string type, string? threshold) => new()
    {
        Rows = [new ClockRow { Elements = [new ClockElement { Type = type, VisibilityThreshold = threshold }] }],
    };

    [Theory]
    [InlineData("off")]
    [InlineData("Warn")]
    [InlineData("")]
    [InlineData(null)]
    public void ARecognisedThreshold_ValidatesForSave(string? threshold)
    {
        WithThreshold("trackers", threshold).ValidateForSave().Should().BeNull();
    }

    [Fact]
    public void AnUnknownThreshold_IsRefusedForSave_WhereAStoredOneStillReadsAndValidates()
    {
        const string stored = """{ "rows": [{ "elements": [{ "type": "trackers", "visibilityThreshold": "critical" }] }] }""";

        var config = JsonSerializer.Deserialize<ClockFaceConfig>(stored, StorageOptions)!;

        config.Validate().Should().BeNull();
        config.ValidateForSave().Should().Be("visibilityThreshold: must be one of Off, Always, Info, Warn, Hazard, Urgent");
        DashboardVisibilities.Read(config.Rows[0].Elements[0].VisibilityThreshold).Should().Be(DashboardVisibility.Always);
    }

    [Fact]
    public void ForSave_AnInvalidSettingIsReportedBeforeAnUnknownThreshold()
    {
        var config = WithThreshold("chart", "critical");
        config.Rows[0].Elements[0].ChartConfig = new ClockChartConfig { PredictionMinutes = 7 };

        config.ValidateForSave().Should().StartWith("predictionMinutes");
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData("", true)]
    [InlineData("https://images.example/face.png?size=2", true)]
    [InlineData("http://images.example/face.png", false)]
    [InlineData("https://name:word@images.example/face.png", false)]
    [InlineData("/face.png", false)]
    [InlineData("https:/images.example/face.png", false)]
    [InlineData("https:images.example/face.png", false)]
    [InlineData("https:///images.example/face.png", false)]
    [InlineData("data:image/png;base64,AAAA", false)]
    [InlineData("javascript:alert(1)", false)]
    public void ForSave_ABackgroundImageIsAtAnHttpsAddress(string? address, bool saves)
    {
        var config = new ClockFaceConfig { Settings = new ClockSettings { BackgroundImage = address } };

        config.Validate().Should().BeNull("a stored face still reads");
        if (saves)
            config.ValidateForSave().Should().BeNull();
        else
            config.ValidateForSave().Should().StartWith("settings.backgroundImage:");
    }
}
