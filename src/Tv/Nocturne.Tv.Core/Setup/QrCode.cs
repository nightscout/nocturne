using QRCoder;

namespace Nocturne.Tv.Core.Setup;

/// <summary>A QR code as the dark bars to draw, counted in its own squares.</summary>
/// <param name="Side">How many squares it is wide and high, with the light border that a phone needs around it.</param>
/// <param name="Bars">Dark squares that lie next to each other in a row, as one bar.</param>
public sealed record QrCode(int Side, IReadOnlyList<(int X, int Y, int Width)> Bars)
{
    public static QrCode Of(string text)
    {
        using var generator = new QRCodeGenerator();
        using var data = generator.CreateQrCode(text, QRCodeGenerator.ECCLevel.M);
        var rows = data.ModuleMatrix;
        List<(int, int, int)> bars = [];
        for (var y = 0; y < rows.Count; y++)
        {
            for (var x = 0; x < rows[y].Length; x++)
            {
                var start = x;
                while (x < rows[y].Length && rows[y][x])
                    x++;
                if (x > start)
                    bars.Add((start, y, x - start));
            }
        }

        return new QrCode(rows.Count, bars);
    }
}
