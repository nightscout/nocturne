using FluentAssertions;
using Nocturne.Tv.Core.Alerts;
using Nocturne.Tv.Core.Drawing;
using Xunit;

namespace Nocturne.Tv.Core.Tests;

public class ThemeTests
{
    private static readonly GlucoseLimits Limits = new(55, 70, 180, 250);

    /// <summary>What a browser shows for the stylesheets of the web app.</summary>
    [Theory]
    [InlineData("nocturne", "030712", "101828", "920C10", "992F00", "00554D", "2D3FA5", "8E002C")]
    [InlineData("nightscout", "000000", "000000", "950000", "5F5D00", "005D00", "585100", "900000")]
    public void A_theme_has_the_colors_of_the_web_app(
        string name, string page, string side, string veryLow, string low, string inRange, string high, string veryHigh)
    {
        var theme = Theme.Of(name, "theme");

        Near(theme.Page, page);
        Near(theme.Side, side);
        Near(theme.Field(GlucoseField.VeryLow), veryLow);
        Near(theme.Field(GlucoseField.Low), low);
        Near(theme.Field(GlucoseField.InRange), inRange);
        Near(theme.Field(GlucoseField.High), high);
        Near(theme.Field(GlucoseField.VeryHigh), veryHigh);
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData("nocturne", "theme")]
    [InlineData("one of a later version", "another")]
    public void Without_a_choice_that_the_TV_knows_it_has_the_default_colors(string? colorTheme, string? rangePalette)
    {
        Theme.Of(colorTheme, rangePalette).Should().Be(Theme.Nocturne);
    }

    [Fact]
    public void The_distinct_palette_changes_the_ranges_but_not_the_page_nor_in_range()
    {
        var (own, distinct) = (Theme.Of("trio", "theme"), Theme.Of("trio", "clarity"));

        (distinct.Page, distinct.Ranges.InRange).Should().Be((own.Page, own.Ranges.InRange));
        foreach (var field in new[] { GlucoseField.VeryLow, GlucoseField.Low, GlucoseField.High, GlucoseField.VeryHigh })
            distinct.Field(field).Should().NotBe(own.Field(field));
        new[] { GlucoseField.VeryLow, GlucoseField.Low, GlucoseField.High, GlucoseField.VeryHigh }.Select(distinct.Field).Should().OnlyHaveUniqueItems();
    }

    [Fact]
    public void The_Nightscout_theme_keeps_its_ranges_with_the_distinct_palette()
    {
        var (own, distinct) = (Theme.Of("nightscout", null), Theme.Of("nightscout", "clarity"));

        distinct.Ranges.Should().Be(own.Ranges);
        distinct.Field(GlucoseField.High).Should().Be(own.Field(GlucoseField.High));
    }

    [Fact]
    public void The_distinct_palette_has_its_colors_on_the_graph_where_the_ranges_begin()
    {
        var theme = Theme.Of("nocturne", "clarity");

        theme.Of(20, Limits).Should().Be(theme.Ranges.VeryLow);
        theme.Of(70, Limits).Should().Be(theme.Ranges.Low);
        theme.Of(125, Limits).Should().Be(theme.Ranges.InRange);
        theme.Of(180, Limits).Should().Be(theme.Ranges.High);
        theme.Of(400, Limits).Should().Be(theme.Ranges.VeryHigh);
        Theme.Nocturne.Of(180, Limits).Should().NotBe(theme.Of(180, Limits));
    }

    [Theory]
    [InlineData("nocturne")]
    [InlineData("nightscout")]
    public void Without_limits_no_color_says_low_or_high(string name)
    {
        var theme = Theme.Of(name, "clarity");

        theme.Of(40, null).Should().Be(theme.Muted);
    }

    [Fact]
    public void Hues_blend_by_the_shorter_way_round()
    {
        new Oklch(0.5, 0.1, 350).Towards(new Oklch(0.7, 0.2, 30), 0.5).Hue.Should().BeApproximately(370, 1e-9);
        new Oklch(0.5, 0.1, 10).Towards(new Oklch(0.7, 0.2, 330), 0.5).Hue.Should().BeApproximately(-10, 1e-9);
    }

    public static TheoryData<string, string> AllThemes()
    {
        var all = new TheoryData<string, string>();
        foreach (var theme in new[] { "nocturne", "trio", "aaps", "classic", "nightscout" })
        {
            all.Add(theme, "theme");
            all.Add(theme, "clarity");
        }

        return all;
    }

    [Theory]
    [MemberData(nameof(AllThemes))]
    public void All_text_can_be_read_on_what_is_behind_it(string colorTheme, string rangePalette)
    {
        var theme = Theme.Of(colorTheme, rangePalette);

        foreach (GlucoseField field in Enum.GetValues(typeof(GlucoseField)))
        {
            Contrast(theme.OnField(field), theme.Field(field)).Should().BeGreaterThan(4.5, $"{field} has words on it");
            Contrast(theme.StrongOnField(field), theme.Field(field)).Should().BeGreaterThan(4.5, $"{field} has a name on it");
            Contrast(theme.Newest(field), theme.Page).Should().BeGreaterThan(3, $"the newest dot in {field} is on the page");
        }

        Contrast(theme.Text, theme.Side).Should().BeGreaterThan(4.5);
        Contrast(theme.Text, theme.Row).Should().BeGreaterThan(4.5);
        Contrast(theme.Muted, theme.Side).Should().BeGreaterThan(3, "it is large text");
        Contrast(theme.Muted, theme.Page).Should().BeGreaterThan(3, "it is large text");
        Contrast(theme.OnSelected, theme.Selected).Should().BeGreaterThan(4.5);
    }

    private static double Contrast(Oklch a, Oklch b)
    {
        static double Light(byte channel) => channel / 255.0 is var c && c <= 0.04045 ? c / 12.92 : Math.Pow((c + 0.055) / 1.055, 2.4);
        static double Luminance(Rgb c) => (0.2126 * Light(c.R)) + (0.7152 * Light(c.G)) + (0.0722 * Light(c.B));
        var (x, y) = (Luminance(a.Rgb) + 0.05, Luminance(b.Rgb) + 0.05);
        return Math.Max(x, y) / Math.Min(x, y);
    }

    private static void Near(Oklch color, string hex)
    {
        var (r, g, b) = color.Rgb;
        var expected = Convert.FromHexString(hex);
        new[] { r - expected[0], g - expected[1], b - expected[2] }.Should().OnlyContain(off => Math.Abs(off) <= 2, $"{r:X2}{g:X2}{b:X2} is to be {hex}");
    }
}
