using Nocturne.Tv.Core.Alerts;
using Nocturne.Tv.Core.Charts;
using Nocturne.Tv.Core.Drawing;
using Nocturne.Tv.Core.Setup;
using Tizen.NUI;
using Tizen.NUI.BaseComponents;
using Theme = Nocturne.Tv.Core.Drawing.Theme;

namespace Nocturne.Tv;

/// <summary>
/// The glucose on the app's own screen, as the web app shows it: a field in the color of its range, from which a
/// line runs down to the newest glucose on the graph. Several people have a lower field each, under each other. The full
/// chart of one person has its legend below.
/// </summary>
internal sealed class GlucoseView
{
    public const int Left = 600;
    private const int Width = 1920 - Left;
    private const int Height = 1080;
    private const int Edge = 60;
    private const int HoursHeight = 60;
    private const int PlotLeft = 130;
    private const int PlotRight = Width - 100;
    private const int ChartTop = 290;
    private const int LegendTop = 968;

    private static readonly HorizontalAlignment[] Sides = [HorizontalAlignment.Begin, HorizontalAlignment.Center, HorizontalAlignment.End];

    /// <summary>The pictures on the screen. The TV frees one when nothing holds its address.</summary>
    private readonly List<ImageUrl> _pictures = [];

    private readonly View _graphs = Look.Box(0, 0, Width, Height, Color.Transparent);
    private readonly View _legend = Look.Box(0, LegendTop, Width, Height - LegendTop, Color.Transparent);
    private readonly List<ImageUrl> _swatches = [];

    private IReadOnlyList<GlucosePanel> _shown = [];
    private IReadOnlyList<LegendItem> _items = [];
    private ChartPart? _selected;
    private Theme _theme = Theme.Nocturne;

    public View View { get; } = Look.Box(Left, 0, Width, Height, Color.Transparent);

    public GlucoseView()
    {
        View.Add(_graphs);
        View.Add(_legend);
    }

    /// <summary>
    /// Draws <paramref name="panels"/>. Only when they, the parts to show or the colors changed, which is about once a minute: the
    /// remote would be slow if each press drew the graphs again. The legend, where a press moves something, is drawn apart.
    /// </summary>
    public void Draw(IReadOnlyList<GlucosePanel> panels, SetupChart? chart, DateTimeOffset now, Theme theme)
    {
        var items = chart?.Legend ?? [];
        var legendIsNew = !items.SequenceEqual(_items) || theme != _theme;
        if (!panels.SequenceEqual(_shown) || legendIsNew)
        {
            (_shown, _theme) = ([], theme);
            Empty(_graphs, _pictures);
            AddPanels(panels, [.. items.Where(i => i.Shown).Select(i => i.Part)], now);
            _shown = panels;
        }

        if (legendIsNew || chart?.Selected != _selected)
        {
            _items = [];
            Empty(_legend, _swatches);
            AddLegend(items, chart?.Selected);
            (_items, _selected) = (items, chart?.Selected);
        }
    }

    private static void Empty(View view, List<ImageUrl> pictures)
    {
        while (view.ChildCount > 0)
        {
            var old = view.GetChildAt(0);
            view.Remove(old);
            old.Dispose();
        }

        foreach (var picture in pictures)
            picture.Dispose();
        pictures.Clear();
    }

    private void AddPanels(IReadOnlyList<GlucosePanel> panels, IReadOnlyCollection<ChartPart> parts, DateTimeOffset now)
    {
        var hoursAt = Height - HoursHeight;
        if (panels.Count == 1 && panels[0] is { Chart: { } chart, History: not null } full)
        {
            AddLowField(full);
            hoursAt = LegendTop - 48;
            AddChart(full, chart, parts, now, ChartTop, hoursAt - ChartTop - 6);
        }
        else if (panels.Count == 1)
        {
            AddField(panels[0]);
            AddGraph(panels[0], now, top: 440, Height - 440 - HoursHeight, scale: 2);
        }
        else
        {
            for (var i = 0; i < panels.Count; i++)
            {
                var room = (Height - HoursHeight) / panels.Count;
                var bar = panels.Count == 2 ? 120 : 92;
                AddBar(panels[i], i * room, bar);
                AddGraph(panels[i], now, (i * room) + bar, room - bar, panels.Count == 2 ? 1.75 : 1.4);
            }
        }

        // The graphs go back equally far, so the hours under the last one are those of all.
        if (panels.Any(p => p.History is not null))
            AddHours(hoursAt);
    }

    private void AddField(GlucosePanel panel)
    {
        var color = ColorOn(panel);
        _graphs.Add(Look.Box(0, 0, Width, 440, Look.Of(_theme.Field(panel.Field))));
        _graphs.Add(Look.Line(panel.Name ?? "Current glucose", Edge, 36, Width - (2 * Edge), 48, 36, color));
        AddValue(panel, 78, 220, 232, 104);
        _graphs.Add(Look.Line(panel.State, Edge, 300, Width - (2 * Edge), 60, 50, Strong(panel), Weight.Bold));
        if (panel.Detail is { } detail)
            _graphs.Add(Look.Line(detail, Edge, 364, 800, 48, 38, color, Weight.SemiBold));
        AddAge(panel, 364, 300, 48, 38);
    }

    /// <summary>The field over the full chart, which needs more of the screen.</summary>
    private void AddLowField(GlucosePanel panel)
    {
        var color = ColorOn(panel);
        _graphs.Add(Look.Box(0, 0, Width, ChartTop, Look.Of(_theme.Field(panel.Field))));
        _graphs.Add(Look.Line(panel.Name ?? "Current glucose", Edge, 16, Width - (2 * Edge), 44, 32, color));
        AddValue(panel, 54, 160, 168, 76);
        var state = Look.Line(panel.State, Edge, 220, 600, 54, 44, Strong(panel), Weight.Bold);
        _graphs.Add(state);
        if (panel.Detail is { } detail)
            _graphs.Add(Look.Line(detail, Edge + state.NaturalSize2D.Width + 28, 220, 620, 54, 36, color, Weight.SemiBold));
        AddAge(panel, 220, 240, 54, 36);
    }

    /// <summary>The number, with its unit and its arrow under each other beside it.</summary>
    private void AddValue(GlucosePanel panel, int top, int height, int pixels, int arrow)
    {
        var color = ColorOn(panel);
        var value = Look.Line(panel.Value, Edge, top, 900, height, pixels, color, Weight.SemiBold);
        _graphs.Add(value);
        var beside = Edge + value.NaturalSize2D.Width + 40;
        if (panel.Unit is { } unit)
            _graphs.Add(Look.Line(unit, beside, top + (height / 8), 300, 48, pixels / 6, color, Weight.SemiBold));
        if (panel.Trend is { } trend)
            _graphs.Add(Arrow(trend, panel.Field, beside - 8, top + (height * 7 / 16), arrow));
    }

    private void AddBar(GlucosePanel panel, int top, int height)
    {
        var color = ColorOn(panel);
        _graphs.Add(Look.Box(0, top, Width, height, Look.Of(_theme.Field(panel.Field))));
        _graphs.Add(Look.Line(panel.Name ?? "", Edge, top, 290, height, 38, Strong(panel), Weight.Bold));
        var value = Look.Line(panel.Value, 370, top, 260, height, height * 3 / 4, color, Weight.SemiBold);
        _graphs.Add(value);
        var beside = 370 + value.NaturalSize2D.Width + 18;
        if (panel.Unit is { } unit)
        {
            var label = Look.Line(unit, beside, top + 4, 130, height, 30, color, Weight.SemiBold);
            _graphs.Add(label);
            beside += label.NaturalSize2D.Width + 14;
        }

        if (panel.Trend is { } trend)
            _graphs.Add(Arrow(trend, panel.Field, beside, top + ((height - 52) / 2), 52));
        _graphs.Add(Look.Line(panel.State, 780, top, 300, height, 38, Strong(panel), Weight.Bold));
        AddAge(panel, top, 180, height, 32);
    }

    private void AddAge(GlucosePanel panel, int top, int width, int height, int pixels)
    {
        if (panel.Age is not { } age)
            return;
        var label = Look.Line(age, Width - Edge - width, top, width, height, pixels, ColorOn(panel), Weight.SemiBold);
        label.HorizontalAlignment = HorizontalAlignment.End;
        _graphs.Add(label);
    }

    private void AddGraph(GlucosePanel panel, DateTimeOffset now, int top, int height, double scale)
    {
        if (panel.History is not { } history)
            return;
        var graph = GlucoseGraph.Of(history, now, _theme);
        var plot = new Plot(PlotLeft, (int)(26 * scale), PlotRight, height - (int)(8 * scale));
        _graphs.Add(Image(GlucosePictures.Graph(graph, panel.Field, Width, height, plot, scale, _theme), 0, top, _pictures));
        foreach (var limit in new[] { graph.Low, graph.High }.OfType<GraphLine>())
        {
            var label = Look.Line(limit.Label, 0, top + (int)plot.Down(limit.Y) - 20, PlotLeft - 20, 40, 30, Look.Of(_theme.Muted));
            label.HorizontalAlignment = HorizontalAlignment.End;
            _graphs.Add(label);
        }
    }

    private void AddChart(
        GlucosePanel panel, TreatmentChart chart, IReadOnlyCollection<ChartPart> parts, DateTimeOffset now, int top, int height)
    {
        var plot = new Plot(PlotLeft, 14, PlotRight, height - 4);
        var (picture, texts) = ChartPictures.Draw(panel, chart, parts, now, Width, height, plot, scale: 2, _theme);
        _graphs.Add(Image(picture, 0, top, _pictures));
        foreach (var text in texts)
        {
            // What is measured here is only about right, so the label has room to spare.
            var room = (int)text.Width + 60;
            var left = (int)text.X - (text.Side == TextSide.Start ? 0 : text.Side == TextSide.Middle ? room / 2 : room);
            var label = Look.Line(text.Text, left, top + (int)text.Y - 20, room, 40, text.Pixels, Look.Of(text.Color), Weight.SemiBold);
            label.HorizontalAlignment = Sides[(int)text.Side];
            _graphs.Add(label);
        }
    }

    private void AddLegend(IReadOnlyList<LegendItem> items, ChartPart? selected)
    {
        const int Column = (Width - 60) / SetupScreen.LegendColumns;
        const int RowHeight = 48;
        for (var i = 0; i < items.Count; i++)
        {
            var (item, on) = (items[i], items[i].Part == selected);
            var background = on ? _theme.Selected : _theme.Page;
            var box = Look.Box(
                30 + (i % SetupScreen.LegendColumns * Column), i / SetupScreen.LegendColumns * (RowHeight + 4), Column - 6, RowHeight, Look.Of(background), 12);
            var ink = Look.Of(on ? _theme.OnSelected : item.Shown ? _theme.Text : _theme.Muted);
            var label = Look.Line(item.Name, 52, 0, Column - 62, RowHeight, 27, ink, item.Shown ? Weight.SemiBold : Weight.Regular);
            // A hidden part is crossed out and has no color, as its color is not on the chart.
            if (item.Shown)
                box.Add(Image(ChartPictures.Swatch(item.Part, 32, 28, background, _theme), 12, (RowHeight - 28) / 2, _swatches));
            else
                box.Add(Look.Box(12, (RowHeight / 2) - 1, 40 + label.NaturalSize2D.Width, 3, ink));
            box.Add(label);
            _legend.Add(box);
        }
    }

    private void AddHours(int top)
    {
        for (var i = 0; i < Sides.Length; i++)
        {
            var hours = GlucoseGraph.Hours * (2 - i) / 2;
            var label = Look.Line(
                hours == 0 ? "Now" : $"{hours} h ago", PlotLeft + (i * (PlotRight - PlotLeft - 200) / 2), top, 200, 40, 30, Look.Of(_theme.Muted));
            label.HorizontalAlignment = Sides[i];
            _graphs.Add(label);
        }
    }

    private ImageView Arrow(TrendArrow trend, GlucoseField field, int x, int y, int size) =>
        Image(GlucosePictures.Arrow(trend, size, field, _theme), x, y, _pictures);

    private static ImageView Image(Picture picture, int x, int y, List<ImageUrl> keep)
    {
        using var pixels = new PixelData(
            picture.Pixels, (uint)picture.Pixels.Length, (uint)picture.Width, (uint)picture.Height, PixelFormat.RGBA8888);
        var url = pixels.GenerateUrl();
        keep.Add(url);
        return new ImageView(url.ToString())
        {
            Position2D = new Position2D(x, y),
            Size2D = new Size2D(picture.Width, picture.Height),
        };
    }

    private Color ColorOn(GlucosePanel panel) => Look.Of(_theme.OnField(panel.Field));

    private Color Strong(GlucosePanel panel) => Look.Of(_theme.StrongOnField(panel.Field));
}
