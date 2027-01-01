using Nocturne.Tv.Core.Alerts;
using Nocturne.Tv.Core.Drawing;
using Tizen.NUI;
using Tizen.NUI.BaseComponents;

namespace Nocturne.Tv;

/// <summary>
/// The glucose on the app's own screen, as the web app shows it: a field in the color of its range, from which a
/// line runs down to the newest glucose on the graph. Several people have a lower field each, under each other.
/// </summary>
internal sealed class GlucoseView
{
    public const int Left = 600;
    private const int Width = 1920 - Left;
    private const int Height = 1080;
    private const int Edge = 60;
    private const int HoursHeight = 60;
    private const int PlotLeft = 130;
    private const int PlotRight = Width - 80;

    private static readonly Color OnField = new(0.933f, 0.969f, 0.973f, 1f);
    private static readonly Color OnGray = new(0.725f, 0.745f, 0.784f, 1f);

    private static readonly HorizontalAlignment[] Sides = [HorizontalAlignment.Begin, HorizontalAlignment.Center, HorizontalAlignment.End];

    /// <summary>The pictures on the screen. The TV frees one when nothing holds its address.</summary>
    private readonly List<ImageUrl> _pictures = [];

    private IReadOnlyList<GlucosePanel> _shown = [];

    public View View { get; } = Look.Box(Left, 0, Width, Height, Color.Transparent);

    /// <summary>
    /// Draws <paramref name="panels"/>. Only when they changed, which is about once a minute: the remote would be
    /// slow if each press drew the graphs again.
    /// </summary>
    public void Draw(IReadOnlyList<GlucosePanel> panels, DateTimeOffset now)
    {
        if (panels.SequenceEqual(_shown))
            return;
        _shown = [];
        while (View.ChildCount > 0)
        {
            var old = View.GetChildAt(0);
            View.Remove(old);
            old.Dispose();
        }

        foreach (var picture in _pictures)
            picture.Dispose();
        _pictures.Clear();

        if (panels.Count == 1)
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
            AddHours();
        _shown = panels;
    }

    private void AddField(GlucosePanel panel)
    {
        var color = ColorOn(panel);
        View.Add(Look.Box(0, 0, Width, 440, Look.Of(GlucoseColors.Field(panel.Field))));
        View.Add(Look.Line(panel.Name ?? "Current glucose", Edge, 36, Width - (2 * Edge), 48, 36, color));
        var value = Look.Line(panel.Value, Edge, 78, 900, 220, 232, color, Weight.SemiBold);
        View.Add(value);
        var beside = Edge + value.NaturalSize2D.Width + 40;
        if (panel.Unit is { } unit)
            View.Add(Look.Line(unit, beside, 106, 300, 48, 38, color, Weight.SemiBold));
        if (panel.Trend is { } trend)
            View.Add(Arrow(trend, panel.Field, beside - 8, 174, 104));
        View.Add(Look.Line(panel.State, Edge, 300, Width - (2 * Edge), 60, 50, Strong(panel), Weight.Bold));
        if (panel.Detail is { } detail)
            View.Add(Look.Line(detail, Edge, 364, 800, 48, 38, color, Weight.SemiBold));
        AddAge(panel, 364, 300, 48, 38);
    }

    private void AddBar(GlucosePanel panel, int top, int height)
    {
        var color = ColorOn(panel);
        View.Add(Look.Box(0, top, Width, height, Look.Of(GlucoseColors.Field(panel.Field))));
        View.Add(Look.Line(panel.Name ?? "", Edge, top, 290, height, 38, Strong(panel), Weight.Bold));
        var value = Look.Line(panel.Value, 370, top, 260, height, height * 3 / 4, color, Weight.SemiBold);
        View.Add(value);
        var beside = 370 + value.NaturalSize2D.Width + 18;
        if (panel.Unit is { } unit)
        {
            var label = Look.Line(unit, beside, top + 4, 130, height, 30, color, Weight.SemiBold);
            View.Add(label);
            beside += label.NaturalSize2D.Width + 14;
        }

        if (panel.Trend is { } trend)
            View.Add(Arrow(trend, panel.Field, beside, top + ((height - 52) / 2), 52));
        View.Add(Look.Line(panel.State, 780, top, 300, height, 38, Strong(panel), Weight.Bold));
        AddAge(panel, top, 180, height, 32);
    }

    private void AddAge(GlucosePanel panel, int top, int width, int height, int pixels)
    {
        if (panel.Age is not { } age)
            return;
        var label = Look.Line(age, Width - Edge - width, top, width, height, pixels, ColorOn(panel), Weight.SemiBold);
        label.HorizontalAlignment = HorizontalAlignment.End;
        View.Add(label);
    }

    private void AddGraph(GlucosePanel panel, DateTimeOffset now, int top, int height, double scale)
    {
        if (panel.History is not { } history)
            return;
        var graph = GlucoseGraph.Of(history, now);
        var plot = new Plot(PlotLeft, (int)(26 * scale), PlotRight, height - (int)(8 * scale));
        View.Add(Image(GlucosePictures.Graph(graph, panel.Field, Width, height, plot, scale), 0, top));
        foreach (var limit in new[] { graph.Low, graph.High }.OfType<GraphLine>())
        {
            var label = Look.Line(limit.Label, 0, top + (int)plot.Down(limit.Y) - 20, PlotLeft - 20, 40, 30, Look.Muted);
            label.HorizontalAlignment = HorizontalAlignment.End;
            View.Add(label);
        }
    }

    private void AddHours()
    {
        for (var i = 0; i < Sides.Length; i++)
        {
            var hours = GlucoseGraph.Hours * (2 - i) / 2;
            var label = Look.Line(
                hours == 0 ? "Now" : $"{hours} h ago", PlotLeft + (i * (PlotRight - PlotLeft - 200) / 2), Height - HoursHeight, 200, 40, 30, Look.Muted);
            label.HorizontalAlignment = Sides[i];
            View.Add(label);
        }
    }

    private ImageView Arrow(TrendArrow trend, GlucoseField field, int x, int y, int size) =>
        Image(GlucosePictures.Arrow(trend, size, field, new Rgb(0xEE, 0xF7, 0xF8)), x, y);

    private ImageView Image(Picture picture, int x, int y)
    {
        using var pixels = new PixelData(
            picture.Pixels, (uint)picture.Pixels.Length, (uint)picture.Width, (uint)picture.Height, PixelFormat.RGBA8888);
        var url = pixels.GenerateUrl();
        _pictures.Add(url);
        return new ImageView(url.ToString())
        {
            Position2D = new Position2D(x, y),
            Size2D = new Size2D(picture.Width, picture.Height),
        };
    }

    private static Color ColorOn(GlucosePanel panel) => panel.Field is GlucoseField.Old or GlucoseField.None ? OnGray : OnField;

    private static Color Strong(GlucosePanel panel) => panel.Field is GlucoseField.Old or GlucoseField.None ? Look.Text : OnField;
}
