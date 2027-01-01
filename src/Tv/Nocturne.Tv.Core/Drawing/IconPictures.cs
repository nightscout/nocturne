namespace Nocturne.Tv.Core.Drawing;

public enum Icon
{
    Settings,
    SoundOff,
    Open,
    Warning,
}

/// <summary>Draws the icons, from lines with round ends on a square of 24 as those of the web app are.</summary>
public static class IconPictures
{
    private const double LineWidth = 2.2;

    private static readonly Place[] Triangle = [new(12, 4), new(21.5, 20), new(2.5, 20), new(12, 4)];
    private static readonly Place[] Speaker = [new(11, 5), new(6, 9), new(3, 9), new(3, 15), new(6, 15), new(11, 19), new(11, 5)];

    public static Picture Draw(Icon icon, int size, Oklch ink, Oklch background)
    {
        var picture = new Picture(size, size, background.Rgb);
        var scale = size / 24.0;
        foreach (var line in LinesOf(icon))
        {
            Place[] places = [.. line.Select(p => new Place(p.X * scale, p.Y * scale))];
            for (var i = 0; i < places.Length; i++)
            {
                if (i > 0)
                    picture.Line(places[i - 1], places[i], LineWidth * scale, ink.Rgb);
                picture.Disc(places[i], LineWidth * scale / 2, ink.Rgb);
            }
        }

        return picture;
    }

    private static Place[][] LinesOf(Icon icon) => icon switch
    {
        Icon.Settings =>
        [
            [new(4, 7), new(11, 7)], [new(17, 7), new(20, 7)], [new(4, 17), new(7, 17)], [new(13, 17), new(20, 17)],
            Circle(14, 7), Circle(10, 17),
        ],
        Icon.SoundOff => [Speaker, [new(16, 9.5), new(21, 14.5)], [new(21, 9.5), new(16, 14.5)]],
        Icon.Warning => [Triangle, [new(12, 10), new(12, 14)], [new(12, 17)]],
        _ => [[new(9, 6), new(15, 12), new(9, 18)]],
    };

    private static Place[] Circle(double x, double y) =>
        [.. Enumerable.Range(0, 25).Select(i => new Place(x + (3 * Math.Cos(i * Math.PI / 12)), y + (3 * Math.Sin(i * Math.PI / 12))))];
}
