using Nocturne.Tv.Core.Drawing;
using Tizen.NUI;
using Tizen.NUI.BaseComponents;
using Theme = Nocturne.Tv.Core.Drawing.Theme;

namespace Nocturne.Tv;

internal enum Weight
{
    Regular,
    SemiBold,
    Bold,
}

/// <summary>The colors and text sizes of the app, for a screen of 1920 by 1080 seen from a sofa.</summary>
internal static class Look
{
    /// <summary>The font of the web app, from the files in res/fonts.</summary>
    public const string Font = "Cabin";

    // For the cards, which are over video, so their colors do not follow a theme.
    public static readonly Color Text = Of(Theme.Nocturne.Text);
    public static readonly Color Muted = Of(Theme.Nocturne.Muted);
    public static readonly Color Card = new(0.06f, 0.07f, 0.11f, 0.94f);
    public static readonly Color Row = Of(Theme.Nocturne.Row);
    public static readonly Color Selected = Of(Theme.Nocturne.Selected);
    public static readonly Color OnSelected = Of(Theme.Nocturne.OnSelected);
    public static readonly Color Critical = new(0.94f, 0.27f, 0.30f, 1f);
    public static readonly Color Warning = new(0.96f, 0.70f, 0.20f, 1f);
    public static readonly Color Info = new(0.40f, 0.62f, 0.95f, 1f);

    public static Color Of(Oklch color) => Of(color.Rgb);

    public static Color Of(Rgb color)
    {
        var (r, g, b) = color;
        return new Color(r / 255f, g / 255f, b / 255f, 1f);
    }

    public static View Box(int x, int y, int width, int height, Color color, float radius = 0) => new()
    {
        Position2D = new Position2D(x, y),
        Size2D = new Size2D(width, height),
        BackgroundColor = color,
        CornerRadius = radius,
    };

    /// <summary>One line of text, cut with an ellipsis where it does not fit.</summary>
    public static TextLabel Line(
        string text, int x, int y, int width, int height, int pixels, Color color, Weight weight = Weight.Regular, bool centered = false)
    {
        // A label lower than a line of its font shows only an ellipsis, and how high that line is differs between TVs.
        var room = Math.Max(height, pixels * 8 / 5);
        var label = Words(text, x, y - (room - height) / 2, width, room, pixels, color, weight);
        label.MultiLine = false;
        label.VerticalAlignment = VerticalAlignment.Center;
        if (centered)
            label.HorizontalAlignment = HorizontalAlignment.Center;
        return label;
    }

    /// <summary>Text over as many lines as it needs.</summary>
    public static TextLabel Words(string text, int x, int y, int width, int height, int pixels, Color color, Weight weight = Weight.Regular)
    {
        var label = new TextLabel(text)
        {
            Position2D = new Position2D(x, y),
            Size2D = new Size2D(width, height),
            FontFamily = Font,
            PixelSize = pixels,
            TextColor = color,
            MultiLine = true,
            Ellipsis = true,
            // What someone wrote is never markup.
            EnableMarkup = false,
        };
        label.FontStyle = new PropertyMap().Add("weight", new PropertyValue(weight switch
        {
            Weight.Bold => "bold",
            Weight.SemiBold => "semiBold",
            _ => "normal",
        }));
        return label;
    }
}
