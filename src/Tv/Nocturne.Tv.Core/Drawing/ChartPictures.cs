using Nocturne.Tv.Core.Alerts;
using Nocturne.Tv.Core.Charts;

namespace Nocturne.Tv.Core.Drawing;

/// <summary>What is at the place of a text.</summary>
public enum TextSide
{
    Start,
    Middle,
    End,
}

/// <summary>A text on the chart, which the TV writes over the picture.</summary>
/// <param name="Text">The text.</param>
/// <param name="X">Where its <paramref name="Side"/> is, from the left of the picture.</param>
/// <param name="Y">Where its middle is, from the top.</param>
/// <param name="Side">What of it is at <paramref name="X"/>.</param>
/// <param name="Pixels">How high its letters are.</param>
/// <param name="Color">Its color.</param>
public readonly record struct ChartText(string Text, double X, double Y, TextSide Side, int Pixels, Rgb Color)
{
    /// <summary>About how wide it is. Only the TV can measure it.</summary>
    public double Width => Text.Length * Pixels * 0.56;
}

/// <summary>A picture, and the texts to write over it.</summary>
/// <param name="Picture">The picture.</param>
/// <param name="Texts">The texts.</param>
/// <param name="Newest">Where the newest glucose is in the picture, or null when it is not shown.</param>
public sealed record ChartDrawing(Picture Picture, IReadOnlyList<ChartText> Texts, Place? Newest);

/// <summary>
/// Draws the full chart of the web app: from the top the basal, a lane for each kind of time that is shown, the
/// glucose, and the insulin and carbs on board with what was given.
/// </summary>
public static class ChartPictures
{
    /// <param name="panel">The glucose, which has a history.</param>
    /// <param name="chart">What shows besides it.</param>
    /// <param name="shown">The parts to draw.</param>
    /// <param name="now">The right side of the chart, or where its forecast begins.</param>
    /// <param name="width">How wide the picture is.</param>
    /// <param name="height">How high it is.</param>
    /// <param name="plot">Where the chart is in it.</param>
    /// <param name="side">Where the field is.</param>
    /// <param name="scale">How many pixels of the TV stand for one of the web app.</param>
    /// <param name="theme">The colors.</param>
    public static ChartDrawing Draw(
        GlucosePanel panel, TreatmentChart chart, IReadOnlyCollection<ChartPart> shown, DateTimeOffset now, int width, int height,
        Plot plot, FieldSide side, double scale, Theme theme)
    {
        var drawer = new Drawer(new Picture(width, height, theme.Page.Rgb), chart, shown, now, ForecastOf(panel, shown), plot, side, scale, theme);
        drawer.Draw(panel);
        return new ChartDrawing(drawer.Picture, drawer.Texts, drawer.Newest);
    }

    /// <summary>The forecast that is drawn, or null when there is none or it is hidden.</summary>
    public static GlucoseForecast? ForecastOf(GlucosePanel panel, IReadOnlyCollection<ChartPart> shown) =>
        shown.Contains(ChartPart.Forecast) ? panel.Forecast : null;

    /// <summary>What a part looks like, for the legend.</summary>
    /// <param name="part">The part.</param>
    /// <param name="width">How wide the picture is.</param>
    /// <param name="height">How high it is.</param>
    /// <param name="background">What it is on.</param>
    /// <param name="theme">The colors.</param>
    public static Picture Swatch(ChartPart part, int width, int height, Oklch background, Theme theme)
    {
        var picture = new Picture(width, height, background.Rgb);
        var (colors, middle) = (theme.Chart, height / 2.0);
        // A pale color has to be told from what it is on, so each area has an edge.
        void Area(double left, double right, double top, Ink fill, Ink edge)
        {
            picture.Box(left, top, right, height - 4, edge);
            picture.Box(left + 2, top + 2, right - 2, height - 6, background);
            picture.Box(left + 2, top + 2, right - 2, height - 6, fill);
        }

        switch (part)
        {
            case ChartPart.Glucose:
                picture.Disc(new Place(width * 0.2, middle + 4), 4, theme.Ranges.Low.Rgb);
                picture.Disc(new Place(width * 0.5, middle), 4, theme.Ranges.InRange.Rgb);
                picture.Disc(new Place(width * 0.8, middle - 4), 4, theme.Ranges.High.Rgb);
                break;
            case ChartPart.Basal:
                Area(2, middle + 2, middle, colors.Basal, colors.Basal);
                Area(middle + 2, width - 2, 4, colors.TemporaryBasal, colors.Bolus);
                break;
            case ChartPart.Iob:
                Area(2, width - 2, 6, colors.Iob, colors.Bolus);
                break;
            case ChartPart.Cob:
                Area(2, width - 2, 6, CarbsOnBoard(theme), colors.Carbs);
                break;
            case ChartPart.Bolus:
                AddTriangle(picture, new Place(width / 2.0, middle - 5), 11, down: true, colors.Bolus);
                break;
            case ChartPart.Carbs:
                AddTriangle(picture, new Place(width / 2.0, middle + 5), 11, down: false, colors.Carbs);
                break;
            case ChartPart.Forecast:
                picture.Box(2, 5, width - 2, height - 5, colors.Forecast.Main with { Opacity = ConeOpacity });
                picture.Dashes([new Place(2, middle), new Place(width - 2, middle)], 7, 4, 3, colors.Forecast.Main);
                break;
            case ChartPart.PumpModes:
                Area(2, width - 2, 6, colors.Modes.Automatic, colors.Modes.Automatic);
                break;
            case ChartPart.Alarms:
                picture.Disc(new Place(width / 2.0, middle), 8, colors.Alarms.Alarm.Color);
                break;
            case ChartPart.Changes:
                picture.Dashes(new Place(width / 2.0, 1), new Place(width / 2.0, height - 1), 6, 4, 3, theme.Muted);
                break;
            case ChartPart.Overrides:
                Area(2, width - 2, 6, colors.Modes.Boost, colors.Modes.Boost);
                break;
            case ChartPart.Profiles:
                Area(2, width - 2, 6, colors.Profile, colors.Profile);
                break;
            case ChartPart.Activities:
                Area(2, middle + 1, 6, colors.Modes.Sleep, colors.Modes.Sleep);
                Area(middle + 3, width - 2, 6, colors.Modes.Exercise, colors.Modes.Exercise);
                break;
        }

        return picture;
    }

    private const double ConeOpacity = 0.2;

    private static Ink CarbsOnBoard(Theme theme) => theme.Chart.Carbs with { Opacity = 0.4 };

    private static void AddTriangle(Picture picture, Place place, double size, bool down, Ink ink, double edge = 0)
    {
        var tip = new Place(place.X, place.Y + (down ? size : -size));
        Place[] corners = [new(place.X - size, place.Y), new(place.X + size, place.Y), tip];
        if (edge == 0)
        {
            picture.Fill(corners, _ => ink.Color, ink.Opacity);
            return;
        }

        for (var i = 0; i < corners.Length; i++)
            picture.Line(corners[i], corners[(i + 1) % corners.Length], edge, ink.Color, ink.Opacity);
    }

    /// <summary>One chart as it is drawn.</summary>
    private sealed class Drawer(
        Picture picture, TreatmentChart chart, IReadOnlyCollection<ChartPart> shown, DateTimeOffset now, GlucoseForecast? forecast, Plot plot,
        FieldSide side, double scale, Theme theme)
    {
        private const int LaneHeight = 36;
        private const int Between = 12;
        private const int Small = 26;
        private const double CarbsPerUnit = 15;

        /// <summary>How long ago the pump may have told what it did and its basal still count as known.</summary>
        private static readonly TimeSpan SyncedWithin = TimeSpan.FromMinutes(10);

        /// <summary>How old the chart may be and still count as of now. It is asked for once a minute.</summary>
        private static readonly TimeSpan CurrentFor = TimeSpan.FromMinutes(3);

        /// <summary>Where what goes on ends: it is not known to go on after the site was last asked.</summary>
        private readonly DateTimeOffset _known = now - chart.KnownUntil > CurrentFor ? chart.KnownUntil : now;
        private readonly DateTimeOffset _start = now.AddHours(-GlucoseGraph.Hours);
        private readonly List<ChartText> _texts = [];

        /// <summary>The texts at the top of the glucose.</summary>
        private readonly Row _overGlucose = new();

        public Picture Picture => picture;
        public IReadOnlyList<ChartText> Texts => _texts;
        public Place? Newest { get; private set; }

        public void Draw(GlucosePanel panel)
        {
            var (top, bottom) = (plot.Top, plot.Bottom);
            var height = bottom - top;
            if (Shows(ChartPart.Basal) && chart.Basal.Count > 0)
            {
                AddBasal(top, top + (height * 14 / 100));
                top += (height * 14 / 100) + Between;
            }

            foreach (var (part, name, spans, opacity) in new[]
                     {
                         (ChartPart.PumpModes, "Mode", chart.PumpModes, 0.6), (ChartPart.Overrides, "Override", chart.Overrides, 0.5),
                         (ChartPart.Profiles, "Profile", chart.Profiles, 0.3), (ChartPart.Activities, "Activity", chart.Activities, 0.5),
                     })
            {
                if (!Shows(part) || spans.Count == 0)
                    continue;
                AddLane(name, spans, opacity, top);
                top += LaneHeight + 4;
            }

            var board = BoardRange();
            if (board is not null || Doses().Any())
            {
                bottom -= height * 23 / 100;
                AddBoard(board, bottom + Between, plot.Bottom);
            }

            AddGlucose(panel, plot with { Top = top + Between, Bottom = bottom });
        }

        private bool Shows(ChartPart part) => shown.Contains(part);

        private bool IsInside(DateTimeOffset at) => at >= _start && at <= now;

        /// <summary>The end of something, or of what is known of it.</summary>
        private DateTimeOffset EndOf(DateTimeOffset? to) => to is { } end && end < _known ? end : _known;

        /// <summary>Marks the time of which nothing is known.</summary>
        private void AddUnknown(double top, double bottom)
        {
            if (_known < now)
                picture.Hatch(X(_known), top, X(now), bottom, 8 * scale, scale, theme.Chart.UnknownBasal with { Opacity = 0.6 }, falling: true);
        }

        private double X(DateTimeOffset at) =>
            plot.Across(Math.Max(0, Math.Min(1, (at - _start).TotalHours / GlucoseGraph.HoursWith(forecast))));

        private void Write(string text, double x, double y, TextSide side, Oklch color, int pixels = Small) =>
            _texts.Add(new ChartText(text, x, y, side, pixels, color.Rgb));

        private void Name(string name, double top, double bottom) =>
            Write(name, plot.Left - 20, (top + bottom) / 2, TextSide.End, theme.Muted);

        private void AddGlucose(GlucosePanel panel, Plot track)
        {
            var graph = GlucoseGraph.Of(panel.History!, now, theme, forecast);
            if (Shows(ChartPart.Overrides))
            {
                foreach (var target in chart.Targets.Where(t => EndOf(t.To) > t.From))
                {
                    var (high, low) = (track.Down(graph.Top(target.High)), track.Down(graph.Top(target.Low)));
                    // A target of one value has no height of its own.
                    picture.Box(X(target.From), high - scale, X(EndOf(target.To)), low + scale, theme.Chart.Override with { Opacity = 0.35 });
                }
            }

            if (forecast is not null)
                AddForecast(forecast, graph, track);
            if (Shows(ChartPart.Changes))
                AddChanges(track);
            if (Shows(ChartPart.Alarms))
                AddAlarms(track);
            if (!Shows(ChartPart.Glucose))
                return;

            foreach (var limit in new[] { graph.Low, graph.High }.OfType<GraphLine>())
                Write(limit.Label, plot.Left - 20, track.Down(limit.Y), TextSide.End, theme.Muted, 28);
            GlucosePictures.Add(picture, graph, panel.Field, track, side, scale, theme, forecast is not null);
            Newest = GlucosePictures.Newest(graph, track);
            foreach (var stick in chart.FingerSticks.Where(s => IsInside(s.At)))
            {
                var place = new Place(X(stick.At), track.Down(graph.Top(stick.Mgdl)));
                picture.Disc(place, 5 * scale, theme.Text.Rgb);
                picture.Disc(place, 3.5 * scale, theme.Of(stick.Mgdl, panel.History!.Limits).Rgb);
            }
        }

        /// <summary>The forecast, as the web app draws it.</summary>
        private void AddForecast(GlucoseForecast shown, GlucoseGraph graph, Plot track)
        {
            var (end, colors) = (now + shown.Ahead, theme.Chart.Forecast);
            if (shown.IsEstimate)
            {
                // A glucose that is too high to measure is at the top itself. Further down there is room then, above the alarms.
                var isHigh = GlucosePictures.Newest(graph, track)?.Y < (track.Top + track.Bottom) / 2;
                var label = new ChartText(
                    "Forecast (estimate)", plot.Right, isHigh ? track.Down(0.75) : track.Top + 14, TextSide.End, Small, theme.Muted.Rgb);
                if (!isHigh)
                    _overGlucose.Take(label);
                _texts.Add(label);
            }

            Place At(DateTimeOffset at, double mgdl) => new(X(at), track.Down(graph.Top(mgdl)));
            var cone = shown.Cone.Where(c => c.At <= end).ToList();
            if (cone.Count > 1)
            {
                picture.Fill(
                    [.. cone.Select(c => At(c.At, c.Highest)), .. cone.Select(c => At(c.At, c.Lowest)).Reverse()], _ => colors.Main.Color, ConeOpacity);
                picture.Dashes([.. cone.Select(c => At(c.At, (c.Lowest + c.Highest) / 2))], 4 * scale, 2 * scale, scale, colors.Main);
            }

            foreach (var line in shown.Lines)
            {
                Place[] places = [.. line.Points.Where(p => p.At <= end).Select(p => At(p.At, p.Mgdl))];
                if (line.Strong)
                    picture.Dashes(places, 6 * scale, 3 * scale, 2 * scale, colors.Of(line.Curve));
                else
                    picture.Dashes(places, 4 * scale, 2 * scale, scale, colors.Of(line.Curve) with { Opacity = 0.8 });
            }
        }

        private void AddChanges(Plot track)
        {
            foreach (var change in chart.Changes.Where(c => IsInside(c.At)))
            {
                var x = X(change.At);
                picture.Dashes(new Place(x, track.Top), new Place(x, track.Bottom), 4 * scale, 3 * scale, scale, theme.Muted);
                // Beside the line, on the side with room.
                var label = new ChartText(change.Label, x + 10, track.Top + 14, TextSide.Start, Small, theme.Text.Rgb);
                if (x + 10 + label.Width > X(now))
                    label = label with { X = x - 10, Side = TextSide.End };
                if (_overGlucose.Take(label))
                    _texts.Add(label);
            }
        }

        private void AddAlarms(Plot track)
        {
            var free = new Row();
            foreach (var alarm in chart.Alarms.Where(a => IsInside(a.At)))
            {
                var (x, y) = (X(alarm.At), track.Bottom - (5 * scale));
                picture.Disc(new Place(x, y), 5 * scale, ColorOf(alarm.Color).Color);
                var label = new ChartText(alarm.Label, x + (7 * scale), y, TextSide.Start, Small, theme.Text.Rgb);
                if (x + (7 * scale) + label.Width > X(now))
                    label = label with { X = x - (7 * scale), Side = TextSide.End };
                if (free.Take(label))
                    _texts.Add(label);
            }
        }

        private Ink ColorOf(string name) => theme.Chart.Of(name) ?? theme.Muted;

        /// <summary>The basal hangs down from the top, as in the web app.</summary>
        private void AddBasal(int top, int bottom)
        {
            var highest = chart.Basal.Max(b => Math.Max(b.Rate ?? 0, b.Scheduled ?? 0));
            var most = highest > 0 ? highest * 1.1 : 1;
            double Y(double rate) => top + (rate / most * (bottom - top));
            Name("Basal", top, bottom);
            if (highest > 0)
                Write($"{TreatmentChart.Number(highest, 2)} U/h", X(now) + 8, Y(highest), TextSide.Start, theme.Muted, 24);

            for (var i = 0; i < chart.Basal.Count; i++)
            {
                var step = chart.Basal[i];
                var end = EndOf(i + 1 < chart.Basal.Count ? chart.Basal[i + 1].At : null);
                if (end <= _start || step.At >= _known)
                    continue;
                var (left, right) = (X(step.At), X(end));
                if (step.Rate is not { } rate)
                {
                    picture.Hatch(left, top, right, bottom, 8 * scale, scale, theme.Chart.UnknownBasal with { Opacity = 0.6 }, falling: true);
                    continue;
                }

                var under = step.OnScheduled ? Math.Min(rate, step.Scheduled ?? 0) : 0;
                picture.Box(left, top, right, Y(under), theme.Chart.Basal);
                var (fill, edge, opacity) = ColorsOf(step.Kind);
                picture.Box(left, Y(under), right, Y(rate), fill with { Opacity = fill.Opacity * opacity });
                if (step.Kind == BasalKind.Inferred)
                    picture.Hatch(left, top, right, Y(rate), 8 * scale, scale, theme.Muted, falling: false);
                if (edge is { } line)
                    picture.Box(left, Math.Max(top, Y(rate) - scale), right, Math.Max(top + scale, Y(rate)), line);
            }

            AddSchedule(Y);
            AddUnknown(top, bottom);
            if (chart.PumpSyncedAt is { } synced && now - synced > SyncedWithin)
            {
                picture.Hatch(X(synced), top, X(now), bottom, 8 * scale, scale / 2, new Ink(theme.Muted.Rgb, 0.4));
                if (!IsInside(synced))
                {
                    _texts.Add(new ChartText("No pump sync", plot.Left + 10, bottom - 14, TextSide.Start, Small, theme.Text.Rgb));
                    return;
                }

                picture.Dashes(new Place(X(synced), top), new Place(X(synced), bottom), 4 * scale, 3 * scale, scale, theme.Muted);
                var label = new ChartText("Last pump sync", X(synced) + 10, bottom - 14, TextSide.Start, Small, theme.Text.Rgb);
                _texts.Add(label.X + label.Width > X(now) ? label with { X = X(synced) - 10, Side = TextSide.End } : label);
            }
        }

        private void AddSchedule(Func<double, double> y)
        {
            for (var i = 0; i < chart.Basal.Count; i++)
            {
                // Steps with one scheduled rate make one line, whose dashes then do not begin again at each.
                var (first, scheduled) = (chart.Basal[i], chart.Basal[i].Scheduled);
                while (i + 1 < chart.Basal.Count && chart.Basal[i + 1].Scheduled == scheduled)
                    i++;
                var end = EndOf(i + 1 < chart.Basal.Count ? chart.Basal[i + 1].At : null);
                if (scheduled is { } rate && end > first.At)
                    picture.Dashes(new Place(X(first.At), y(rate)), new Place(X(end), y(rate)), 4 * scale, 4 * scale, scale, new Ink(theme.Muted.Rgb, 0.8));
            }
        }

        private (Ink Fill, Ink? Edge, double Opacity) ColorsOf(BasalKind kind) => kind switch
        {
            BasalKind.Temporary => (theme.Chart.TemporaryBasal, theme.Chart.Bolus, 0.8),
            BasalKind.ExtendedBolus => (theme.Chart.ExtendedBolus, theme.Chart.ExtendedBolus, 0.9),
            BasalKind.Suspended => (theme.Chart.Modes.Suspended, theme.Chart.Modes.Suspended, 0.5),
            BasalKind.Inferred => (theme.Chart.Basal, null, 0.6),
            _ => (theme.Chart.Basal, null, 1),
        };

        private void AddLane(string name, IReadOnlyList<ChartSpan> spans, double opacity, int top)
        {
            Name(name, top, top + LaneHeight);
            picture.Box(plot.Left, top, X(now), top + LaneHeight, new Ink(theme.Row.Rgb, 0.5));
            var inside = spans.Where(s => EndOf(s.To) > _start && s.From < _known).OrderBy(s => s.From).ToList();
            for (var i = 0; i < inside.Count; i++)
            {
                var span = inside[i];
                var (left, right) = (X(span.From), X(EndOf(span.To)));
                // One that begins during another covers it: a suspension is above the mode it suspends.
                var color = theme.Page.Rgb.Towards(ColorOf(span.Color).Color, opacity);
                picture.Box(left, top + 2, Math.Max(left + 2, right - 2), top + LaneHeight - 2, new Ink(color));
                var room = Math.Min(right, i + 1 < inside.Count ? X(inside[i + 1].From) : right) - left;
                var label = new ChartText(span.Label, left + 10, top + (LaneHeight / 2.0), TextSide.Start, Small, InkOn(color));
                if (label.Width + 16 <= room)
                    _texts.Add(label);
            }

            AddUnknown(top + 2, top + LaneHeight - 2);
        }

        /// <summary>Text that can be read on <paramref name="color"/>.</summary>
        private Rgb InkOn(Rgb color) =>
            (color.R * 0.299) + (color.G * 0.587) + (color.B * 0.114) > 140 ? new Rgb(0, 0, 0) : new Rgb(255, 255, 255);

        /// <summary>From the least to the most units on board, or null when there is none to draw.</summary>
        private (double Least, double Most)? BoardRange()
        {
            List<double> units =
            [
                .. Shows(ChartPart.Iob) ? chart.Iob.Where(v => IsInside(v.At)).Select(v => v.Value ?? 0) : [],
                .. Shows(ChartPart.Cob) ? chart.Cob.Where(v => IsInside(v.At)).Select(v => (v.Value ?? 0) / CarbsPerUnit) : [],
            ];
            var (least, most) = (Math.Min(0, units.DefaultIfEmpty().Min()), units.DefaultIfEmpty().Max());
            return most - least > 0.01 ? (least, most + ((most - least) * 0.1)) : null;
        }

        private IEnumerable<(ChartPart Part, Dose Dose, bool Up, Ink Ink)> Doses()
        {
            (ChartPart, IReadOnlyList<Dose>, bool, Ink)[] kinds =
            [
                (ChartPart.Bolus, chart.Boluses, false, theme.Chart.Bolus), (ChartPart.Basal, chart.BasalInjections, false, theme.Chart.TemporaryBasal with { Opacity = 1 }),
                (ChartPart.Carbs, chart.Carbs, true, theme.Chart.Carbs),
            ];
            return kinds.Where(k => Shows(k.Item1))
                .SelectMany(k => k.Item2.Where(d => IsInside(d.At)).Select(d => (k.Item1, d, k.Item3, k.Item4)));
        }

        /// <summary>The insulin and carbs on board, and on a line through the middle what was given: carbs up, insulin down.</summary>
        private void AddBoard((double Least, double Most)? range, int top, int bottom)
        {
            if (range is var (least, most))
            {
                double Y(double units) => bottom - ((units - least) / (most - least) * (bottom - top));
                if (Shows(ChartPart.Cob))
                    AddArea(chart.Cob, v => Y(v / CarbsPerUnit), Y(0), CarbsOnBoard(theme), theme.Chart.Carbs);
                if (Shows(ChartPart.Iob))
                {
                    AddArea(chart.Iob, Y, Y(0), theme.Chart.Iob with { Opacity = theme.Chart.Iob.Opacity * 0.6 }, theme.Chart.Bolus);
                    var highest = chart.Iob.Where(v => IsInside(v.At)).Select(v => v.Value ?? 0).DefaultIfEmpty().Max();
                    if (highest > 0)
                        Write($"{TreatmentChart.Number(highest, 1)} U", X(now) + 8, Y(highest), TextSide.Start, theme.Muted, 24);
                }

                Name(Shows(ChartPart.Iob) ? Shows(ChartPart.Cob) ? "IOB/COB" : "IOB" : "COB", top, bottom);
            }

            var middle = (top + bottom) / 2.0;
            var size = 6 * scale;
            var (above, below) = (new Row(), new Row());
            // The largest first: where there is no room for every amount, the small ones go without.
            foreach (var (part, dose, up, ink) in Doses().OrderByDescending(d => d.Dose.Amount))
            {
                var x = X(dose.At);
                AddTriangle(picture, new Place(x, middle), size, down: !up, ink, dose.Automatic ? scale : 0);
                var text = part == ChartPart.Carbs ? $"{TreatmentChart.Number(dose.Amount, 0)} g" : $"{TreatmentChart.Number(dose.Amount, 2)} U";
                var label = new ChartText(text, x, middle + ((size + 15) * (up ? -1 : 1)), TextSide.Middle, Small, theme.Text.Rgb);
                if ((up ? above : below).Take(label))
                    _texts.Add(label);
            }
        }

        /// <summary>An area from nothing on board to the line, in as many pieces as there are times that are known.</summary>
        private void AddArea(IReadOnlyList<ChartValue> values, Func<double, double> y, double zero, Ink fill, Ink edge)
        {
            var piece = new List<Place>();
            void Close()
            {
                if (piece.Count > 1)
                {
                    picture.Fill([new Place(piece[0].X, zero), .. piece, new Place(piece[piece.Count - 1].X, zero)], _ => fill.Color, fill.Opacity);
                    for (var i = 1; i < piece.Count; i++)
                        picture.Line(piece[i - 1], piece[i], scale, edge.Color, edge.Opacity);
                }

                piece.Clear();
            }

            // The one just before the chart begins takes the area to its left side.
            foreach (var value in values.Where(v => v.At <= now && v.At > _start.AddMinutes(-10)))
            {
                if (value.Value is { } known)
                    piece.Add(new Place(X(value.At), y(known)));
                else
                    Close();
            }

            Close();
        }
    }

    /// <summary>A line of texts that do not run into each other.</summary>
    private sealed class Row
    {
        private readonly List<(double From, double To)> _taken = [];

        /// <summary>Takes the room for a text. False when another has it.</summary>
        public bool Take(ChartText text)
        {
            var from = text.Side switch
            {
                TextSide.Start => text.X,
                TextSide.Middle => text.X - (text.Width / 2),
                _ => text.X - text.Width,
            };
            var to = from + text.Width + 8;
            if (_taken.Any(t => from < t.To && to > t.From))
                return false;
            _taken.Add((from, to));
            return true;
        }
    }
}
