using System.Globalization;
using System.Text.RegularExpressions;
using FluentAssertions;
using Nocturne.Tests.Shared.Infrastructure;
using Nocturne.Tv.Core.Drawing;
using Xunit;

namespace Nocturne.Tv.Core.Tests;

/// <summary>
/// The TV cannot read the stylesheets of the web app, so it has a copy of their colors. A color that is changed there
/// fails here until the TV has it too.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Category", "Guard")]
public partial class WebColorsTests
{
    private const string Styles = "src/Web/packages/ui/src/styles";

    private static readonly string[] Base =
        ["src/Web/packages/ui/src/theme.css", "src/Web/packages/charts/src/themes/nocturne.css", $"{Styles}/nocturne-theme.css"];

    [GeneratedRegex(@"/\*.*?\*/", RegexOptions.Singleline)]
    private static partial Regex Comment();

    [GeneratedRegex(@"--(?<name>[\w-]+):\s*(?<value>[^;{}]+);")]
    private static partial Regex Token();

    [GeneratedRegex(@"^(?<kind>oklch|rgba?)\((?<parts>[^)]*)\)$")]
    private static partial Regex Function();

    [Theory]
    [InlineData("nocturne")]
    [InlineData("trio")]
    [InlineData("aaps")]
    [InlineData("classic")]
    [InlineData("nightscout")]
    public void A_theme_has_the_colors_of_its_stylesheet_on_a_dark_page(string name)
    {
        var tokens = TokensOf(name == "nocturne" ? Base : [.. Base, $"{Styles}/{name}-theme.css"]);
        var theme = Theme.Of(name, null);
        var (ranges, chart, modes) = (theme.Ranges, theme.Chart, theme.Chart.Modes);

        Differences(tokens, new()
        {
            ["background"] = theme.Page, ["sidebar"] = theme.Side, ["muted"] = theme.Row, ["foreground"] = theme.Text, ["muted-foreground"] = theme.Muted,
            ["primary"] = theme.Selected, ["primary-foreground"] = theme.OnSelected,
            ["glucose-very-low"] = ranges.VeryLow, ["glucose-low"] = ranges.Low, ["glucose-in-range"] = ranges.InRange,
            ["glucose-high"] = ranges.High, ["glucose-very-high"] = ranges.VeryHigh,
            ["insulin-bolus"] = chart.Bolus, ["insulin-basal"] = chart.Basal, ["insulin-temp-basal"] = chart.TemporaryBasal,
            ["insulin-extended-bolus"] = chart.ExtendedBolus, ["insulin-basal-unknown"] = chart.UnknownBasal,
            ["iob-basal"] = chart.Iob, ["carbs"] = chart.Carbs, ["chart-1"] = chart.Profile, ["chart-2"] = chart.Override,
            ["pump-mode-automatic"] = modes.Automatic, ["pump-mode-limited"] = modes.Limited, ["pump-mode-manual"] = modes.Manual,
            ["pump-mode-boost"] = modes.Boost, ["pump-mode-ease-off"] = modes.EaseOff, ["pump-mode-sleep"] = modes.Sleep,
            ["pred-main"] = chart.Forecast.Main, ["pred-iob"] = chart.Forecast.Iob, ["pred-zt"] = chart.Forecast.ZeroTemp,
            ["pred-uam"] = chart.Forecast.Uam, ["pred-cob"] = chart.Forecast.Cob,
            ["pump-mode-exercise"] = modes.Exercise, ["pump-mode-suspended"] = modes.Suspended, ["pump-mode-off"] = modes.Off,
            ["pump-mode-liberty"] = modes.Liberty,
            ["system-event-alarm"] = chart.Alarms.Alarm, ["system-event-hazard"] = chart.Alarms.Hazard,
            ["system-event-warning"] = chart.Alarms.Warning, ["system-event-info"] = chart.Alarms.Info,
        }).Should().BeEmpty("Theme.cs of the TV has to follow the stylesheets");
    }

    [Fact]
    public void The_distinct_palette_has_the_colors_of_its_stylesheet_on_a_dark_page()
    {
        var ranges = Theme.Of("nocturne", "clarity").Ranges;

        Differences(TokensOf([$"{Styles}/range-palette.css"]), new()
        {
            ["glucose-very-low"] = ranges.VeryLow, ["glucose-low"] = ranges.Low, ["glucose-high"] = ranges.High, ["glucose-very-high"] = ranges.VeryHigh,
        }).Should().BeEmpty("Theme.cs of the TV has to follow the stylesheets");
    }

    /// <summary>The last value of each token: the ones for a dark page come after the ones for a light page.</summary>
    private static Dictionary<string, string> TokensOf(IEnumerable<string> files)
    {
        var tokens = new Dictionary<string, string>();
        foreach (var file in files)
        {
            foreach (Match token in Token().Matches(Comment().Replace(File.ReadAllText(Path.Combine(RepoTree.Root, file)), "")))
                tokens[token.Groups["name"].Value] = token.Groups["value"].Value.Trim();
        }

        return tokens;
    }

    private static List<string> Differences(Dictionary<string, string> tokens, Dictionary<string, Ink> ofTv)
    {
        var differences = new List<string>();
        foreach (var (name, ink) in ofTv)
        {
            var value = tokens.GetValueOrDefault(name, "nothing");
            // The TV has some colors in another notation, which rounds a little differently.
            if (Parse(value) is not { } web || Math.Abs(web.Opacity - ink.Opacity) > 0.001
                || Math.Max(Math.Abs(web.Color.R - ink.Color.R), Math.Max(Math.Abs(web.Color.G - ink.Color.G), Math.Abs(web.Color.B - ink.Color.B))) > 2)
                differences.Add($"--{name} is {value} in the stylesheet and {ink} on the TV");
        }

        return differences;
    }

    private static Ink? Parse(string value)
    {
        if (value.StartsWith('#') && value.Length == 7)
            return new Ink(new Rgb(Convert.ToByte(value[1..3], 16), Convert.ToByte(value[3..5], 16), Convert.ToByte(value[5..7], 16)));
        if (Function().Match(value) is not { Success: true } function)
            return null;
        var parts = function.Groups["parts"].Value.Split([' ', ',', '/'], StringSplitOptions.RemoveEmptyEntries)
            .Select(p => p.EndsWith('%') ? Number(p[..^1]) / 100 : Number(p)).ToList();
        var color = function.Groups["kind"].Value == "oklch"
            ? new Oklch(parts[0], parts[1], parts[2]).Rgb
            : new Rgb((byte)parts[0], (byte)parts[1], (byte)parts[2]);
        return new Ink(color, parts.Count > 3 ? parts[3] : 1);
    }

    private static double Number(string text) => double.Parse(text, CultureInfo.InvariantCulture);
}
