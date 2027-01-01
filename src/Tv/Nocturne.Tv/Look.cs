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

    /// <summary>A part of the screen as large as all of it, for what is drawn together.</summary>
    public static View Screen() => Box(0, 0, 1920, 1080, Color.Transparent);

    public static void Move(View view, int x, int y, int width, int height, Color color) =>
        (view.Position2D, view.Size2D, view.BackgroundColor) = (new Position2D(x, y), new Size2D(width, height), color);

    /// <summary>Takes everything off <paramref name="view"/>.</summary>
    /// <param name="view">The view.</param>
    /// <param name="pictures">The pictures on it. The TV frees one when nothing holds its address.</param>
    public static void Empty(View view, List<ImageUrl>? pictures = null)
    {
        while (view.ChildCount > 0)
        {
            var old = view.GetChildAt(0);
            view.Remove(old);
            old.Dispose();
        }

        foreach (var picture in pictures ?? [])
            picture.Dispose();
        pictures?.Clear();
    }

    /// <summary>A picture at its own size. Its address goes to <paramref name="keep"/>, see <see cref="Empty"/>.</summary>
    public static ImageView Image(Picture picture, int x, int y, List<ImageUrl> keep)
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

    public static ImageView Logo(int x, int y, int size, float radius) =>
        new(Tizen.Applications.Application.Current.DirectoryInfo.SharedResource + "nocturne-tv.png")
        {
            Position2D = new Position2D(x, y),
            Size2D = new Size2D(size, size),
            CornerRadius = radius,
        };

    /// <summary>A button that goes on to something else.</summary>
    public static View Button(
        string text, int x, int y, int width, int height, int pixels, bool selected, Theme theme, List<ImageUrl> keep)
    {
        var (background, ink) = selected ? (theme.Selected, theme.OnSelected) : (theme.Row, theme.Text);
        var button = Box(x, y, width, height, Of(background), 16);
        button.Add(Line(text, 32, 0, width - 120, height, pixels, Of(ink), selected ? Weight.Bold : Weight.SemiBold));
        button.Add(Image(IconPictures.Draw(Icon.Open, 36, ink, background), width - 64, (height - 36) / 2, keep));
        return button;
    }

    /// <summary>How wide the text of a label is.</summary>
    public static int WidthOf(TextLabel label) => (int)Math.Ceiling((double)label.NaturalSize2D.Width);

    /// <summary>Moves a label of one line and changes its size.</summary>
    public static void Resize(TextLabel label, int x, int y, int width, int height, int pixels)
    {
        var room = RoomFor(height, pixels);
        (label.Position2D, label.Size2D, label.PixelSize) = (new Position2D(x, y - ((room - height) / 2)), new Size2D(width, room), pixels);
    }

    /// <summary>One line of text, cut with an ellipsis where it does not fit.</summary>
    public static TextLabel Line(
        string text, int x, int y, int width, int height, int pixels, Color color, Weight weight = Weight.Regular, bool centered = false)
    {
        var room = RoomFor(height, pixels);
        var label = Words(text, x, y - (room - height) / 2, width, room, pixels, color, weight);
        label.MultiLine = false;
        label.VerticalAlignment = VerticalAlignment.Center;
        if (centered)
            label.HorizontalAlignment = HorizontalAlignment.Center;
        return label;
    }

    /// <summary>A label lower than a line of its font shows only an ellipsis, and how high that line is differs between TVs.</summary>
    private static int RoomFor(int height, int pixels) => Math.Max(height, pixels * 8 / 5);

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
