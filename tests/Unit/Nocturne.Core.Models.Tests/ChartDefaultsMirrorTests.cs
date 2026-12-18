using System.Globalization;
using System.Text.RegularExpressions;
using FluentAssertions;
using Nocturne.Core.Models.Configuration;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;

namespace Nocturne.Core.Models.Tests;

/// <summary>
/// A preference reads its default before any query can answer, so the web holds one constant per
/// chart default the server owns (<c>lib/stores/chart-defaults.ts</c>). Each must equal the default
/// a <see cref="ClockChartConfig"/> carries and <see cref="ChartOptionsDto"/> serves. The file is
/// read as text, with its comments blanked, so a superseded copy in a comment cannot answer for the
/// live declaration; a declaration renamed, deleted or duplicated fails rather than passing on nothing.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Category", "Guard")]
public class ChartDefaultsMirrorTests
{
    private static readonly string Source = Path.Combine(
        RepoTree.Root, "src", "Web", "packages", "app", "src", "lib", "stores", "chart-defaults.ts");

    private static readonly ClockChartConfig Served = new ChartOptionsDto().ChartDefaults;

    [Fact]
    public void The_prediction_minutes_are_the_servers()
    {
        int.Parse(Declared("DEFAULT_PREDICTION_MINUTES"), CultureInfo.InvariantCulture)
            .Should().Be(Served.PredictionMinutes);
    }

    [Fact]
    public void The_prediction_display_mode_is_the_servers()
    {
        Declared("DEFAULT_PREDICTION_DISPLAY_MODE").Should().Be(Served.PredictionDisplayMode);
    }

    [Fact]
    public void The_chart_color_mode_is_the_servers()
    {
        Declared("DEFAULT_CHART_COLOR_MODE").Should().Be(Served.LineColorMode);
    }

    [Fact]
    public void The_line_color_is_the_servers()
    {
        Declared("DEFAULT_CHART_LINE_COLOR").Should().Be(Served.LineColor);
    }

    [Fact]
    public void The_web_declares_no_default_the_server_does_not_own()
    {
        var declared = Regex.Matches(Blanked(), @"(?m)^export const (\w+)")
            .Select(match => match.Groups[1].Value)
            .Order();

        declared.Should().Equal(
            "DEFAULT_CHART_COLOR_MODE",
            "DEFAULT_CHART_LINE_COLOR",
            "DEFAULT_PREDICTION_DISPLAY_MODE",
            "DEFAULT_PREDICTION_MINUTES");
    }

    private static string Declared(string name)
    {
        var matches = Regex.Matches(
            Blanked(),
            $@"(?m)^export const {name}\b[^=\r\n]*=\s*(?:""(?<text>[^""]*)""|(?<number>\d+))\s*;");

        matches.Count.Should().Be(1, $"{Source} declares {name} once, as a string or whole number literal");
        var match = matches[0];
        return match.Groups["text"].Success ? match.Groups["text"].Value : match.Groups["number"].Value;
    }

    private static string Blanked()
    {
        File.Exists(Source).Should().BeTrue($"{Source} holds the web's chart defaults");
        var text = File.ReadAllText(Source);
        text = Regex.Replace(text, @"/\*.*?\*/", match => Regex.Replace(match.Value, @"[^\r\n]", " "), RegexOptions.Singleline);
        return Regex.Replace(text, @"//[^\r\n]*", match => new string(' ', match.Length));
    }
}
