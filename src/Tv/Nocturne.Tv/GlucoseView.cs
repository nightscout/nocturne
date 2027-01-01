using Nocturne.Tv.Core.Alerts;
using Nocturne.Tv.Core.Charts;
using Nocturne.Tv.Core.Drawing;
using Nocturne.Tv.Core.Setup;
using Tizen.NUI;
using Tizen.NUI.BaseComponents;
using Theme = Nocturne.Tv.Core.Drawing.Theme;

namespace Nocturne.Tv;

/// <summary>
/// The glucose on the app's own screen: for each person a row with the last hours, which run to the right into a field
/// in the color of the range. That is the field of the web app and its line, turned to the side. One person alone has
/// the full chart, with its legend under the field.
/// </summary>
internal sealed class GlucoseView
{
    /// <summary>Where the rows begin and end.</summary>
    public const int Left = 168;
    public const int Right = 1896;

    public const int FieldLeft = 1296;
    public const int FieldWidth = Right - FieldLeft;
    public const int Radius = 16;

    private const int TextLeft = FieldLeft + 32;
    private const int TextWidth = FieldWidth - 64;

    private const int PictureLeft = Left + 8;
    private const int PictureWidth = FieldLeft - PictureLeft;
    private const int PlotLeft = 288;
    private const int PlotRight = 1200;
    private const int ChartBottom = 1004;
    private const int FieldBottom = 784;

    /// <summary>How long the graphs and the colors take to change into the next ones.</summary>
    private const int Fade = 800;

    private static readonly HorizontalAlignment[] Sides = [HorizontalAlignment.Begin, HorizontalAlignment.Center, HorizontalAlignment.End];

    private readonly View _ring = Look.Box(0, 0, 0, 0, Color.Transparent, Radius + 8);
    private readonly View _inRing = Look.Box(0, 0, 0, 0, Color.Transparent, Radius);
    private readonly View _stage = Look.Screen();
    private readonly View _light = Look.Screen();
    private readonly View _words = Look.Screen();
    private readonly View _legend = Look.Screen();
    private readonly List<ImageUrl> _arrows = [];
    private readonly List<ImageUrl> _swatches = [];
    private readonly GlucoseRows _rows = new();
    private readonly Arrivals _arrivals = new();

    private View _graphs = Look.Screen();
    private List<ImageUrl> _pictures = [];
    private Transition? _fade;
    private Transition? _arrival;
    private Graphs? _shown;
    private (SetupChart? Chart, SetupFocus Focus, Theme Theme)? _shownBelow;

    public View View { get; } = Look.Screen();

    public GlucoseView()
    {
        View.Add(_ring);
        View.Add(_inRing);
        View.Add(_stage);
        _stage.Add(_graphs);
        View.Add(_light);
        View.Add(_words);
        View.Add(_legend);
    }

    /// <summary>
    /// Draws what <paramref name="main"/> says, from <paramref name="top"/> down. The graphs only when something in them
    /// changed, which is about once a minute: the remote would be slow if each press drew them again. What a press moves
    /// is drawn apart.
    /// </summary>
    public void Draw(SetupMain main, int top, DateTimeOffset now, Theme theme)
    {
        var rows = _rows.Of([.. main.People.Select(p => (p.Person, p.Panel.Field))], top, now);
        ChartPart[] parts = [.. main.Chart?.Legend.Where(i => i.Shown).Select(i => i.Part) ?? []];
        var graphs = new Graphs([.. main.People.Select(p => p.Panel)], rows, parts, main.Chart is not null, top, theme);
        if (_fade is { IsOver: true })
            End(ref _fade);
        if (_arrival is { IsOver: true })
            End(ref _arrival);
        if (_shown is null || !graphs.IsSameAs(_shown))
            Replace(graphs, _arrivals.Of(main.People), now);

        MoveRing(main, rows, theme);
        if (_shownBelow is not { } below || below.Focus != main.Focus || below.Theme != theme || !IsSame(below.Chart, main.Chart))
        {
            _shownBelow = null;
            Look.Empty(_legend, _swatches);
            AddBelow(main, theme);
            _shownBelow = (main.Chart, main.Focus, theme);
        }
    }

    /// <summary>Ends what moves. What is drawn next is there at once, as nobody saw what was before it.</summary>
    public void Rest()
    {
        End(ref _fade);
        End(ref _arrival);
        _arrivals.Forget();
    }

    private static void End(ref Transition? transition)
    {
        var ended = transition;
        transition = null;
        ended?.Dispose();
    }

    /// <summary>
    /// Draws the graphs again: fading in over the ones there are when a glucose is new, and in their place otherwise. The
    /// words of the fields never fade, as two numbers over each other can be read as neither.
    /// </summary>
    private void Replace(Graphs graphs, IReadOnlyList<int> arrived, DateTimeOffset now)
    {
        var last = _shown;
        _shown = null;
        End(ref _fade);
        var isSamePlace = last is not null && last.Theme == graphs.Theme && last.Top == graphs.Top && last.Rows.SequenceEqual(graphs.Rows);
        if (arrived.Count > 0 || !isSamePlace)
            End(ref _arrival);
        Look.Empty(_words, _arrows);
        List<Place?> dots;
        // The words are there at once. In another ink they would be hard to read on a field that still has its old color.
        var isSameInk = isSamePlace
            && last!.Panels.Zip(graphs.Panels, (before, after) => graphs.Theme.OnField(before.Field) == graphs.Theme.OnField(after.Field)).All(same => same);
        if (arrived.Count == 0 || !isSameInk)
        {
            Look.Empty(_graphs, _pictures);
            dots = AddGraphs(graphs, now);
        }
        else
        {
            var (old, pictures) = (_graphs, _pictures);
            (_graphs, _pictures) = (Look.Screen(), []);
            _stage.Add(_graphs);
            // Before the drawing, so that the old ones also go when that fails.
            _fade = Transition.FadeIn(_graphs, Fade, () =>
            {
                Look.Empty(old, pictures);
                _stage.Remove(old);
                old.Dispose();
            });
            dots = AddGraphs(graphs, now);
        }

        if (arrived.Count > 0 && isSamePlace)
        {
            _arrival = Transition.Arrive(
                _light,
                [
                    .. arrived.Select(i => graphs.IsOne
                        ? (graphs.Panels[i].Field, graphs.Top, FieldBottom - graphs.Top, dots[i])
                        : (graphs.Panels[i].Field, graphs.Rows[i].Top, graphs.Rows[i].Height, dots[i])),
                ], graphs.Theme);
        }

        _shown = graphs;
    }

    private static bool IsSame(SetupChart? a, SetupChart? b) =>
        a is null || b is null ? a is null && b is null : a.Selected == b.Selected && a.Ask == b.Ask && a.Legend.SequenceEqual(b.Legend);

    /// <summary>The ring is around the row, which keeps its own colors: a filled row would look like a range.</summary>
    private void MoveRing(SetupMain main, IReadOnlyList<(int Top, int Height)> rows, Theme theme)
    {
        var at = main.People.ToList().FindIndex(p => p.Person == main.Focused);
        if (at < 0)
        {
            _ring.Hide();
            _inRing.Hide();
            return;
        }

        var (top, height) = rows[at];
        Look.Move(_ring, Left - 8, top - 8, Right - Left + 16, height + 16, Look.Of(theme.Selected));
        Look.Move(_inRing, Left, top, Right - Left, height, Look.Of(theme.Page));
        _ring.Show();
        _inRing.Show();
    }

    /// <summary>Gives the place of the newest dot of each.</summary>
    private List<Place?> AddGraphs(Graphs graphs, DateTimeOffset now)
    {
        var dots = new List<Place?>();
        var theme = graphs.Theme;
        if (graphs.IsOne)
        {
            var (panel, top) = (graphs.Panels[0], graphs.Top);
            AddField(panel, top, FieldBottom - top, theme);
            if (panel is { Chart: { } chart, History: not null })
            {
                dots.Add(AddChart(panel, chart, graphs.Parts, top, now, theme));
                AddTimes(1016, ChartPictures.ForecastOf(panel, graphs.Parts), theme);
            }
            else
            {
                dots.Add(AddGraph(panel, top, ChartBottom - top, 24, 8, FieldBottom - top, 2, now, theme));
                AddTimes(1016, null, theme);
            }

            return dots;
        }

        for (var i = 0; i < graphs.Panels.Count; i++)
        {
            var (top, height) = graphs.Rows[i];
            AddField(graphs.Panels[i], top, height, theme);
            // The corners of the picture would cover the round ones of the ring.
            dots.Add(AddGraph(graphs.Panels[i], top + 6, height - 12, 16, 16, height - 12, SizesFor(height).Scale, now, theme));
        }

        if (graphs.Panels.Count > 0)
            AddTimes(1020, null, theme);
        return dots;
    }

    /// <summary>The sizes in a field, and of the graph beside it. An age or a detail without a height is beside something else.</summary>
    private static (int Padding, int Name, int NameHeight, int Age, int AgeHeight, int State, int StateHeight, int Detail, int DetailHeight, double Scale)
        SizesFor(int height) => height switch
        {
            >= 460 => (28, 42, 52, 34, 44, 56, 64, 38, 48, 1.75),
            >= 300 => (20, 40, 44, 32, 0, 44, 56, 32, 0, 1.6),
            _ => (12, 36, 44, 30, 0, 38, 48, 30, 0, 1.4),
        };

    private void AddField(GlucosePanel panel, int top, int height, Theme theme)
    {
        var sizes = SizesFor(height);
        var isHigh = sizes.AgeHeight > 0;
        var (color, strong) = (Look.Of(theme.OnField(panel.Field)), Look.Of(theme.StrongOnField(panel.Field)));
        _graphs.Add(Look.Box(FieldLeft, top, FieldWidth, height, Look.Of(theme.Field(panel.Field)), Radius));

        var nameTop = top + sizes.Padding;
        var nameWidth = TextWidth;
        if (panel.Age is { } age)
        {
            // Under the name where there is room, so that a long name has the whole line.
            var label = Look.Line(age, TextLeft, nameTop + (isHigh ? sizes.NameHeight : 0), TextWidth, isHigh ? sizes.AgeHeight : sizes.NameHeight, sizes.Age, color, Weight.SemiBold);
            if (!isHigh)
            {
                label.HorizontalAlignment = HorizontalAlignment.End;
                nameWidth -= Look.WidthOf(label) + 24;
            }

            _words.Add(label);
        }

        _words.Add(Look.Line(
            panel.Name ?? "Current glucose", TextLeft, nameTop, nameWidth, sizes.NameHeight, sizes.Name,
            panel.Name is null ? color : strong, panel.Name is null ? Weight.SemiBold : Weight.Bold));

        var stateTop = top + height - sizes.Padding - sizes.StateHeight - sizes.DetailHeight;
        var state = Look.Line(panel.State, TextLeft, stateTop, TextWidth, sizes.StateHeight, sizes.State, strong, Weight.Bold);
        _words.Add(state);
        if (panel.Detail is { } detail)
        {
            var left = isHigh ? 0 : Look.WidthOf(state) + 24;
            var label = Look.Line(
                detail, TextLeft + left, isHigh ? stateTop + sizes.StateHeight : stateTop + 2, TextWidth - left,
                isHigh ? sizes.DetailHeight : sizes.StateHeight, sizes.Detail, color, Weight.SemiBold);
            // Cut off it would say something else, and the arrow says it too.
            if (left + Look.WidthOf(label) <= TextWidth)
                _words.Add(label);
            else
                label.Dispose();
        }

        AddValue(panel, (nameTop + sizes.NameHeight + sizes.AgeHeight + stateTop) / 2, height, color, theme);
    }

    /// <summary>
    /// The number, as large as it fits with its arrow and its unit beside it. Those are under each other, as in the web
    /// app, where the field is high enough for that.
    /// </summary>
    private void AddValue(GlucosePanel panel, int middle, int height, Color color, Theme theme)
    {
        var isLow = height < 300;
        var size = Math.Min(224, height * (isLow ? 50 : 54) / 100);
        var value = Look.Line(panel.Value, 0, 0, TextWidth, size, size, color, Weight.SemiBold);
        var unit = panel.Unit is null ? null : Look.Line(panel.Unit, 0, 0, TextWidth, size, 28, color, Weight.SemiBold);
        var (valueEach, unitEach) = (Look.WidthOf(value) / (double)size, unit is null ? 0 : Look.WidthOf(unit) / 28.0);

        int UnitSize() => isLow ? 28 : Math.Max(28, size / 6);
        int ArrowSize() => size * (isLow ? 60 : 42) / 100;
        double ArrowWidth() => panel.Trend is { } trend ? ArrowSize() * (1 + (0.75 * (trend.Count - 1))) : 0;
        double UnitWidth() => unitEach * UnitSize();
        double Beside() => isLow ? UnitWidth() + ArrowWidth() + (unit is null || panel.Trend is null ? 0 : 20) : Math.Max(UnitWidth(), ArrowWidth());
        while (size > 40 && (valueEach * size) + (size * 0.16) + Beside() > TextWidth)
            size -= 2;

        var digits = (int)Math.Ceiling(valueEach * size);
        Look.Resize(value, TextLeft, middle - (size * 65 / 100), digits + 24, size * 13 / 10, size);
        _words.Add(value);
        var beside = TextLeft + digits + (size * 16 / 100);
        // The digits are 0.7 of their size high.
        var (head, foot) = (middle - (size * 35 / 100), middle + (size * 35 / 100));
        if (panel.Trend is { } arrow)
        {
            var at = isLow || unit is null ? middle - (ArrowSize() / 2) : foot - (ArrowSize() * 9 / 10);
            _words.Add(Look.Image(GlucosePictures.Arrow(arrow, ArrowSize(), panel.Field, theme), beside - (ArrowSize() / 10), at, _arrows));
        }

        if (unit is null)
            return;
        var left = isLow && panel.Trend is not null ? beside + (int)ArrowWidth() + 20 : beside;
        var line = UnitSize() * 13 / 10;
        Look.Resize(unit, left, isLow ? foot - UnitSize() : head - (UnitSize() * 3 / 10), (int)UnitWidth() + 24, line, UnitSize());
        _words.Add(unit);
    }

    /// <summary>The glucose alone.</summary>
    /// <param name="panel">Whose it is.</param>
    /// <param name="top">The top of the picture.</param>
    /// <param name="height">Its height.</param>
    /// <param name="above">How far the highest glucose is under its top.</param>
    /// <param name="below">How far the lowest is above its bottom.</param>
    /// <param name="fieldBottom">Where the field ends, from the top of the picture.</param>
    /// <param name="scale">How many pixels stand for one of the web app.</param>
    /// <param name="now">The right side of the graph.</param>
    /// <param name="theme">The colors.</param>
    /// <returns>Where its newest dot is.</returns>
    private Place? AddGraph(
        GlucosePanel panel, int top, int height, int above, int below, int fieldBottom, double scale, DateTimeOffset now, Theme theme)
    {
        var graph = panel.History is { } history ? GlucoseGraph.Of(history, now, theme) : null;
        var plot = new Plot(PlotLeft - PictureLeft, above, PlotRight - PictureLeft, height - below);
        var side = new FieldSide(PictureWidth, Radius, fieldBottom - Radius);
        _graphs.Add(Look.Image(GlucosePictures.Graph(graph, panel.Field, PictureWidth, height, plot, side, scale, theme), PictureLeft, top, _pictures));
        foreach (var limit in new[] { graph?.Low, graph?.High }.OfType<GraphLine>())
        {
            var label = Look.Line(limit.Label, Left, top + (int)plot.Down(limit.Y) - 20, PlotLeft - 20 - Left, 40, 28, Look.Of(theme.Muted));
            label.HorizontalAlignment = HorizontalAlignment.End;
            _graphs.Add(label);
        }

        return OnScreen(GlucosePictures.Newest(graph, plot), top);
    }

    private static Place? OnScreen(Place? place, int top) => place is { } at ? new Place(PictureLeft + at.X, top + at.Y) : null;

    private Place? AddChart(
        GlucosePanel panel, TreatmentChart chart, IReadOnlyCollection<ChartPart> parts, int top, DateTimeOffset now, Theme theme)
    {
        var height = ChartBottom - top;
        var plot = new Plot(PlotLeft - PictureLeft, 0, PlotRight - PictureLeft, height);
        var side = new FieldSide(PictureWidth, Radius, FieldBottom - top - Radius);
        var (picture, texts, newest) = ChartPictures.Draw(panel, chart, parts, now, PictureWidth, height, plot, side, scale: 2, theme);
        _graphs.Add(Look.Image(picture, PictureLeft, top, _pictures));
        foreach (var text in texts)
        {
            // What is measured here is only about right, so the label has room to spare.
            var room = (int)text.Width + 60;
            var left = PictureLeft + (int)text.X - (text.Side == TextSide.Start ? 0 : text.Side == TextSide.Middle ? room / 2 : room);
            var label = Look.Line(text.Text, left, top + (int)text.Y - 20, room, 40, text.Pixels, Look.Of(text.Color), Weight.SemiBold);
            label.HorizontalAlignment = Sides[(int)text.Side];
            _graphs.Add(label);
        }

        return OnScreen(newest, top);
    }

    private void AddTimes(int top, GlucoseForecast? forecast, Theme theme)
    {
        const int Room = 200;
        foreach (var time in GlucoseGraph.Times(forecast))
        {
            var at = PlotLeft + (int)(time.X * (PlotRight - PlotLeft));
            var left = time.Side == TextSide.Start ? at : time.Side == TextSide.Middle ? at - (Room / 2) : at - Room;
            var label = Look.Line(time.Label, left, top, Room, 40, 28, Look.Of(theme.Muted));
            label.HorizontalAlignment = Sides[(int)time.Side];
            _graphs.Add(label);
        }
    }

    /// <summary>What is under the fields: a hint, or the legend of the chart or the button to ask for it.</summary>
    private void AddBelow(SetupMain main, Theme theme)
    {
        var muted = Look.Of(theme.Muted);
        if (main.Focus == SetupFocus.Person)
            _legend.Add(Look.Line("Press OK for the full chart.", TextLeft, 1020, FieldWidth - 32, 40, 28, muted));
        else if (main.Chart?.Ask is { } ask)
        {
            _legend.Add(Look.Words("This TV has no access to insulin and carbs yet.", TextLeft, 804, TextWidth, 96, 32, muted));
            _legend.Add(Look.Button(ask, FieldLeft, 912, FieldWidth, 88, 34, main.Focus == SetupFocus.Button, theme, _swatches));
        }
        else if (main.Chart is { Legend.Count: > 0 } chart)
        {
            _legend.Add(Look.Line(
                chart.Selected is null ? "Press Right to choose what shows." : "Press OK to show or hide it.", FieldLeft + 12, 794, FieldWidth - 24, 40, 28, muted));
            // With every part there is, five lines have to fit where there are four otherwise.
            var (height, step) = chart.Legend.Count > 4 * SetupScreen.LegendColumns ? (40, 44) : (50, 56);
            for (var i = 0; i < chart.Legend.Count; i++)
            {
                var (column, line) = (i % SetupScreen.LegendColumns, i / SetupScreen.LegendColumns);
                AddPart(chart.Legend[i], chart.Legend[i].Part == chart.Selected, FieldLeft + (column * 201), 838 + (line * step), height, theme);
            }
        }
    }

    private void AddPart(LegendItem item, bool on, int x, int y, int height, Theme theme)
    {
        var background = on ? theme.Selected : item.Shown ? theme.Row : theme.Page;
        var ink = Look.Of(on ? theme.OnSelected : item.Shown ? theme.Text : theme.Muted);
        var box = Look.Box(x, y, 198, height, Look.Of(background), 12);
        var label = Look.Line(item.Name, 48, 0, 148, height, 27, ink, item.Shown ? Weight.SemiBold : Weight.Regular);
        // A hidden part is crossed out and has no color, as its color is not on the chart.
        if (item.Shown)
            box.Add(Look.Image(ChartPictures.Swatch(item.Part, 32, 28, background, theme), 9, (height - 28) / 2, _swatches));
        else
            box.Add(Look.Box(10, (height / 2) - 1, 38 + Look.WidthOf(label), 3, ink));
        box.Add(label);
        _legend.Add(box);
    }

    /// <summary>All that the graphs depend on.</summary>
    private sealed class Graphs(
        IReadOnlyList<GlucosePanel> panels, IReadOnlyList<(int Top, int Height)> rows, IReadOnlyList<ChartPart> parts, bool isOne, int top, Theme theme)
    {
        public IReadOnlyList<GlucosePanel> Panels => panels;
        public IReadOnlyList<(int Top, int Height)> Rows => rows;
        public IReadOnlyList<ChartPart> Parts => parts;
        public bool IsOne => isOne;
        public int Top => top;
        public Theme Theme => theme;

        public bool IsSameAs(Graphs other) =>
            Theme == other.Theme && IsOne == other.IsOne && Top == other.Top
            && Panels.SequenceEqual(other.Panels) && Rows.SequenceEqual(other.Rows) && Parts.SequenceEqual(other.Parts);
    }
}
