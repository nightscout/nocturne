using FluentAssertions;
using Nocturne.Tv.Core.Alerts;
using Nocturne.Tv.Core.Charts;
using Nocturne.Tv.Core.Drawing;
using Xunit;

namespace Nocturne.Tv.Core.Tests;

public class ChartPicturesTests
{
    private static readonly DateTimeOffset Now = new(2027, 1, 1, 12, 0, 0, TimeSpan.Zero);
    private static readonly Theme Colors = Theme.Nocturne;
    private static readonly ChartPart[] All = Enum.GetValues<ChartPart>();

    /// <summary>100 pixels are an hour.</summary>
    private static readonly Plot Plot = new(100, 0, 700, 600);

    private static readonly GlucosePanel Panel = new(null, GlucoseField.InRange, "121", "mg/dL", null, "In range", null, "just now",
        new GlucoseHistory([new GlucosePoint(Now.AddHours(-3), 120), new GlucosePoint(Now.AddMinutes(-1), 121)], new GlucoseLimits(55, 70, 180, 250), Mmol: false));

    private static DateTimeOffset Ago(double hours) => Now.AddHours(-hours);

    private static ChartDrawing Draw(TreatmentChart chart, params ChartPart[] shown) => Draw(null, chart, shown);

    private static ChartDrawing Draw(GlucoseForecast? forecast, TreatmentChart chart, params ChartPart[] shown) =>
        ChartPictures.Draw(Panel with { Forecast = forecast }, chart, shown, Now, 800, 600, Plot, new FieldSide(800, 0, 600), 1, Colors);

    /// <summary>With this an hour is 75 pixels, and now is at 550.</summary>
    private static readonly GlucoseForecast Cone = new(TimeSpan.FromHours(2), false)
    {
        Cone = [new ForecastSpread(Now, 120, 120), new ForecastSpread(Now.AddHours(2), 60, 240), new ForecastSpread(Now.AddHours(4), 60, 240)],
    };

    private static IEnumerable<string> Texts(ChartDrawing drawing) => drawing.Texts.Select(t => t.Text);

    private static Rgb On(Rgb background, Ink ink, double opacity = 1) => background.Towards(ink.Color, ink.Opacity * opacity);

    [Fact]
    public void Basal_hangs_from_the_top_as_long_as_its_rate_held()
    {
        var chart = new TreatmentChart
        {
            Basal = [new BasalStep(Ago(8), 1, 1, BasalKind.Scheduled), new BasalStep(Ago(4), 2, 1, BasalKind.Temporary), new BasalStep(Ago(2), 0, 1, BasalKind.Suspended)],
        };

        var drawing = Draw(chart, ChartPart.Basal);

        drawing.Picture.At(150, 10).Should().Be(On(Colors.Page.Rgb, Colors.Chart.Basal));
        drawing.Picture.At(150, 60).Should().Be(Colors.Page.Rgb);
        drawing.Picture.At(350, 10).Should().Be(On(Colors.Page.Rgb, Colors.Chart.TemporaryBasal, 0.8));
        drawing.Picture.At(350, 60).Should().Be(On(Colors.Page.Rgb, Colors.Chart.TemporaryBasal, 0.8));
        drawing.Picture.At(550, 10).Should().Be(Colors.Page.Rgb, "nothing was given");
        drawing.Picture.At(550, 0).Should().Be(Colors.Chart.Modes.Suspended.Color, "a line still says why");
        Texts(drawing).Should().Equal("Basal", "2 U/h");
    }

    [Fact]
    public void An_extended_bolus_is_on_top_of_the_scheduled_basal()
    {
        var chart = new TreatmentChart { Basal = [new BasalStep(Ago(8), 2, 1, BasalKind.ExtendedBolus, OnScheduled: true)] };

        var picture = Draw(chart, ChartPart.Basal).Picture;

        picture.At(150, 10).Should().Be(On(Colors.Page.Rgb, Colors.Chart.Basal));
        picture.At(150, 60).Should().Be(On(Colors.Page.Rgb, Colors.Chart.ExtendedBolus, 0.9));
    }

    [Theory]
    [InlineData(9, false)]
    [InlineData(11, true)]
    public void A_pump_that_was_not_heard_of_lately_says_since_when(int minutes, bool said)
    {
        var chart = new TreatmentChart { Basal = [new BasalStep(Ago(8), 1, 1, BasalKind.Scheduled)], PumpSyncedAt = Now.AddMinutes(-minutes) };

        Texts(Draw(chart, ChartPart.Basal)).Contains("Last pump sync").Should().Be(said);
    }

    [Fact]
    public void A_mode_that_begins_during_another_covers_it()
    {
        var chart = new TreatmentChart
        {
            PumpModes = [new ChartSpan(Ago(2), Ago(1), "Suspended", "pump-mode-suspended"), new ChartSpan(Ago(20), null, "Automatic", "pump-mode-automatic")],
        };

        var drawing = Draw(chart, ChartPart.PumpModes);

        drawing.Picture.At(300, 16).Should().Be(Colors.Page.Rgb.Towards(Colors.Chart.Modes.Automatic.Color, 0.6));
        drawing.Picture.At(590, 16).Should().Be(Colors.Page.Rgb.Towards(Colors.Chart.Modes.Suspended.Color, 0.6));
        drawing.Picture.At(650, 16).Should().Be(Colors.Page.Rgb.Towards(Colors.Chart.Modes.Automatic.Color, 0.6));
        Texts(drawing).Should().Equal(["Mode", "Automatic"], "the other has no room for its name");
    }

    [Theory]
    [InlineData(2.0 / 60, 690, 690)]
    [InlineData(2, 450, 650)]
    [InlineData(7, null, 150)]
    public void Nothing_goes_on_after_the_site_was_last_asked(double hours, int? known, int last)
    {
        var chart = new TreatmentChart
        {
            Basal = [new BasalStep(Ago(20), 2, 1, BasalKind.Temporary)], PumpModes = [new ChartSpan(Ago(20), null, "", "pump-mode-automatic")],
            Overrides = [new ChartSpan(Ago(20), Now.AddHours(1), "", "chart-1")], Targets = [new TemporaryTarget(Ago(20), null, 140, 150)], KnownUntil = Ago(hours),
        };
        int[] Rows(Picture picture, int x) => [.. Enumerable.Range(0, 600).Where(y => picture.At(x, y) != Colors.Page.Rgb)];

        var (basal, mode, goal) = (Draw(chart, ChartPart.Basal).Picture, Draw(chart, ChartPart.PumpModes).Picture, Draw(chart, ChartPart.Overrides).Picture);

        var given = On(Colors.Page.Rgb, Colors.Chart.TemporaryBasal, 0.8);
        var automatic = Colors.Page.Rgb.Towards(Colors.Chart.Modes.Automatic.Color, 0.6);
        if (known is { } x)
        {
            basal.At(x, 30).Should().Be(given);
            mode.At(x, 16).Should().Be(automatic);
        }

        if (known == last)
            return;
        Enumerable.Range(last - 20, 40).Select(at => basal.At(at, 30)).Should().NotContain(given).And.Contain(c => c != Colors.Page.Rgb, "it is hatched");
        Enumerable.Range(last - 20, 40).Select(at => mode.At(at, 16)).Should().NotContain(automatic);
        Rows(goal, last).Should().OnlyContain(y => y < 40, "only the lane is there");
    }

    [Fact]
    public void A_pump_that_was_not_heard_of_for_the_whole_chart_says_so()
    {
        var chart = new TreatmentChart { Basal = [new BasalStep(Ago(8), 1, 1, BasalKind.Scheduled)], PumpSyncedAt = Ago(7) };

        Texts(Draw(chart, ChartPart.Basal)).Should().Contain("No pump sync");
    }

    [Fact]
    public void Insulin_points_down_and_carbs_up_with_the_amounts_that_fit()
    {
        var chart = new TreatmentChart
        {
            Boluses = [new Dose(Ago(3), 0.1, Automatic: true), new Dose(Ago(2.95), 4), new Dose(Ago(1), 0.25, Automatic: true), new Dose(Ago(7), 9)],
            Carbs = [new Dose(Ago(3), 30.4)],
        };

        var drawing = Draw(chart, ChartPart.Bolus, ChartPart.Carbs);

        Texts(drawing).Should().BeEquivalentTo("30 g", "4 U", "0.25 U");
        var middle = (int)drawing.Texts.Average(t => t.Text == "30 g" ? t.Y : t.Text == "4 U" ? t.Y : 0) * 3 / 2;
        drawing.Picture.At(405, middle + 2).Should().Be(Colors.Chart.Bolus.Color);
        drawing.Picture.At(400, middle - 3).Should().Be(Colors.Chart.Carbs.Color);
        drawing.Picture.At(600, middle + 3).Should().Be(Colors.Page.Rgb, "one that an algorithm gave is only an outline");
    }

    [Fact]
    public void Insulin_on_board_is_not_drawn_where_it_is_not_known()
    {
        var chart = new TreatmentChart
        {
            Iob = [new ChartValue(Ago(6), 2), new ChartValue(Ago(4), 2), new ChartValue(Ago(3), null), new ChartValue(Ago(2), 2), new ChartValue(Ago(0), 2)],
        };

        var drawing = Draw(chart, ChartPart.Iob);

        drawing.Picture.At(200, 590).Should().NotBe(Colors.Page.Rgb);
        drawing.Picture.At(400, 590).Should().Be(Colors.Page.Rgb);
        drawing.Picture.At(600, 590).Should().NotBe(Colors.Page.Rgb);
        Texts(drawing).Should().Equal("2 U", "IOB");
    }

    [Fact]
    public void Nothing_shows_of_what_is_hidden()
    {
        ChartSpan[] span = [new(Ago(4), Ago(1), "Something", "chart-1")];
        ChartEvent[] happened = [new(Ago(2), "Something", "system-event-alarm")];
        var chart = new TreatmentChart
        {
            Basal = [new BasalStep(Ago(8), 1, 1, BasalKind.Temporary)], BasalInjections = [new Dose(Ago(1), 12)], Iob = [new ChartValue(Ago(5), 2), new ChartValue(Ago(1), 1)],
            Cob = [new ChartValue(Ago(5), 20), new ChartValue(Ago(1), 10)], Boluses = [new Dose(Ago(3), 1)], Carbs = [new Dose(Ago(3), 10)],
            FingerSticks = [new GlucosePoint(Ago(1), 100)], PumpModes = span, Overrides = span, Profiles = span, Activities = span,
            Targets = [new TemporaryTarget(Ago(2), null, 140, 150)], Alarms = happened, Changes = happened,
        };
        var empty = new Picture(800, 600, Colors.Page.Rgb).Pixels;

        var hidden = Draw(chart);

        hidden.Picture.Pixels.Should().Equal(empty);
        hidden.Texts.Should().BeEmpty();
        (Panel with { Chart = chart, Forecast = Cone }).Parts.Should().Equal(All);
        foreach (var part in All)
            Draw(Cone, chart, part).Picture.Pixels.Should().NotEqual(empty, $"{part} shows something");
    }

    [Fact]
    public void A_forecast_is_after_now_and_gives_its_room_back_when_it_is_hidden()
    {
        var chart = new TreatmentChart { PumpModes = [new ChartSpan(Ago(20), null, "", "pump-mode-automatic")] };
        int[] Columns(Picture picture, int from, int to, Func<Rgb, bool> has) =>
            [.. Enumerable.Range(0, 800).Where(x => Enumerable.Range(from, to - from).Any(y => has(picture.At(x, y))))];
        var automatic = Colors.Page.Rgb.Towards(Colors.Chart.Modes.Automatic.Color, 0.6);

        var (with, without) = (Draw(Cone, chart, ChartPart.Forecast, ChartPart.PumpModes).Picture, Draw(Cone, chart, ChartPart.PumpModes).Picture);

        Columns(with, 0, 36, c => c == automatic).Max().Should().Be(547);
        Columns(without, 0, 36, c => c == automatic).Max().Should().Be(697);
        var area = On(Colors.Page.Rgb, Colors.Chart.Forecast.Main, 0.2);
        Columns(with, 60, 600, c => c == area).Should().OnlyContain(x => x >= 550 && x < 700).And.Contain([600, 690]);
        Columns(without, 60, 600, c => c != Colors.Page.Rgb).Should().BeEmpty();
    }

    [Fact]
    public void The_line_from_the_field_to_the_newest_glucose_does_not_run_through_the_forecast()
    {
        var strong = new GlucoseForecast(TimeSpan.FromHours(2), IsEstimate: true)
        {
            Lines =
            [
                new ForecastLine(ForecastCurve.Main, Strong: true, [new GlucosePoint(Now, 200), new GlucosePoint(Now.AddHours(2), 200)]),
                new ForecastLine(ForecastCurve.Uam, Strong: false, [new GlucosePoint(Now, 220), new GlucosePoint(Now.AddHours(2), 220)]),
            ],
        };

        var (with, without) = (Draw(strong, new TreatmentChart(), ChartPart.Glucose, ChartPart.Forecast), Draw(strong, new TreatmentChart(), ChartPart.Glucose));

        Texts(with).Should().Contain("Forecast (estimate)");
        Texts(without).Should().NotContain("Forecast (estimate)");
        var (x, y) = ((int)with.Newest!.Value.X, (int)with.Newest.Value.Y);
        x.Should().BeCloseTo(548, 2);
        Enumerable.Range(x + 15, 130).Select(at => with.Picture.At(at, y)).Should().OnlyContain(c => c == Colors.Page.Rgb);
        with.Picture.At(799, y).Should().Be(Colors.Field(GlucoseField.InRange).Rgb);
        Enumerable.Range((int)without.Newest!.Value.X, 20).Select(at => without.Picture.At(at, y)).Should().NotContain(Colors.Page.Rgb);
    }

    [Theory]
    [InlineData(401, false)]
    [InlineData(39, true)]
    public void That_a_forecast_is_an_estimate_stands_away_from_the_newest_glucose(double newest, bool above)
    {
        var history = Panel.History! with { Points = [new GlucosePoint(Now.AddHours(-3), 120), new GlucosePoint(Now.AddMinutes(-1), newest)] };

        var drawing = ChartPictures.Draw(
            Panel with { History = history, Forecast = Cone with { IsEstimate = true } }, new TreatmentChart(), [ChartPart.Glucose, ChartPart.Forecast],
            Now, 800, 600, Plot, new FieldSide(800, 0, 600), 1, Colors);

        var label = drawing.Texts.Single(t => t.Text == "Forecast (estimate)");
        (label.Y < drawing.Newest!.Value.Y).Should().Be(above);
        Math.Abs(label.Y - drawing.Newest.Value.Y).Should().BeGreaterThan(40);
    }

    [Fact]
    public void Each_line_of_a_forecast_has_its_color_and_the_ones_beside_it_are_thinner()
    {
        byte[] Line(ForecastCurve curve, bool strong) => Draw(
            new GlucoseForecast(TimeSpan.FromHours(2), false) { Lines = [new ForecastLine(curve, strong, [new GlucosePoint(Now, 200), new GlucosePoint(Now.AddHours(2), 200)])] },
            new TreatmentChart(), ChartPart.Forecast).Picture.Pixels;

        Enum.GetValues<ForecastCurve>().Select(c => Convert.ToHexString(Line(c, true))).Should().OnlyHaveUniqueItems();
        int Lit(bool strong) => Line(ForecastCurve.Iob, strong).Chunk(4).Count(p => new Rgb(p[0], p[1], p[2]) != Colors.Page.Rgb);
        Lit(false).Should().BePositive().And.BeLessThan(Lit(true));
    }

    [Fact]
    public void Every_part_has_a_swatch_and_only_the_ones_with_data_are_in_the_legend()
    {
        foreach (var part in All)
            ChartPictures.Swatch(part, 32, 28, Colors.Page, Colors).Pixels.Should().NotEqual(new Picture(32, 28, Colors.Page.Rgb).Pixels, $"{part} has one");
        new TreatmentChart().Parts.Should().Equal(ChartPart.Glucose, ChartPart.Basal, ChartPart.Iob, ChartPart.Cob, ChartPart.Bolus, ChartPart.Carbs);
    }
}
