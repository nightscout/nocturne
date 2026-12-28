using Tizen.NUI;
using Tizen.NUI.BaseComponents;

namespace Nocturne.Tv;

/// <summary>The colors and text sizes of the app, for a screen of 1920 by 1080 seen from a sofa.</summary>
internal static class Look
{
    public static readonly Color Text = new(1f, 1f, 1f, 1f);
    public static readonly Color Muted = new(0.75f, 0.77f, 0.82f, 1f);
    public static readonly Color Background = new(0.05f, 0.06f, 0.10f, 1f);
    public static readonly Color Card = new(0.06f, 0.07f, 0.11f, 0.94f);
    public static readonly Color Row = new(0.13f, 0.15f, 0.21f, 1f);
    public static readonly Color Selected = new(0.93f, 0.94f, 0.98f, 1f);
    public static readonly Color OnSelected = new(0.06f, 0.07f, 0.11f, 1f);
    public static readonly Color Critical = new(0.94f, 0.27f, 0.30f, 1f);
    public static readonly Color Warning = new(0.96f, 0.70f, 0.20f, 1f);
    public static readonly Color Info = new(0.40f, 0.62f, 0.95f, 1f);

    public static View Box(int x, int y, int width, int height, Color color, float radius = 0) => new()
    {
        Position2D = new Position2D(x, y),
        Size2D = new Size2D(width, height),
        BackgroundColor = color,
        CornerRadius = radius,
    };

    /// <summary>One line of text, cut with an ellipsis where it does not fit.</summary>
    public static TextLabel Line(
        string text, int x, int y, int width, int height, int pixels, Color color, bool bold = false, bool centered = false)
    {
        // A label lower than a line of its font shows only an ellipsis, and how high that line is differs between TVs.
        var room = Math.Max(height, pixels * 8 / 5);
        var label = Words(text, x, y - (room - height) / 2, width, room, pixels, color, bold);
        label.MultiLine = false;
        label.VerticalAlignment = VerticalAlignment.Center;
        if (centered)
            label.HorizontalAlignment = HorizontalAlignment.Center;
        return label;
    }

    /// <summary>Text over as many lines as it needs.</summary>
    public static TextLabel Words(string text, int x, int y, int width, int height, int pixels, Color color, bool bold = false)
    {
        var label = new TextLabel(text)
        {
            Position2D = new Position2D(x, y),
            Size2D = new Size2D(width, height),
            PixelSize = pixels,
            TextColor = color,
            MultiLine = true,
            Ellipsis = true,
            // What someone wrote is never markup.
            EnableMarkup = false,
        };
        if (bold)
            label.FontStyle = new PropertyMap().Add("weight", new PropertyValue("bold"));
        return label;
    }
}
