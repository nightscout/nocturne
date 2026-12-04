using System.Security.Cryptography;
using Nocturne.Core.Models.Wrapped;
using SkiaSharp;

namespace Nocturne.API.Services.Wrapped;

/// <summary>An uploaded image that passed <see cref="WrappedLinkImages.Check"/>: the server's own PNG of its pixels.</summary>
/// <param name="Sha256">Lowercase hex SHA-256 of <paramref name="Png"/>.</param>
public sealed record CheckedWrappedImage(byte[] Png, string Sha256);

/// <summary>
/// The check an uploaded card or link preview passes before a public link stores it. The browser renders both, so
/// the server cannot prove an upload is the card; it can prove it is a single PNG of the format's exact size, and
/// it stores only a PNG it encoded itself from the decoded pixels. That drops every ancillary chunk, every frame
/// after the first and anything appended after <c>IEND</c>, so a file that is also another format is not served.
/// </summary>
public static class WrappedLinkImages
{
    /// <summary>The largest upload of one image.</summary>
    public const int MaxBytes = 2 * 1024 * 1024;

    /// <summary>
    /// The largest PNG the server's own encoding of an image may come to and still be stored. Its pixels are bounded
    /// by the exact size, but noise encodes far larger than a card does.
    /// </summary>
    public const int MaxStoredBytes = 3 * 1024 * 1024;

    public static (int Width, int Height) SizeOf(WrappedCardFormat format) => format switch
    {
        WrappedCardFormat.Card => (1080, 1350),
        WrappedCardFormat.Preview => (1200, 630),
        _ => throw new ArgumentOutOfRangeException(nameof(format), format, null),
    };

    /// <summary>The image re-encoded, or null when <paramref name="upload"/> is not one PNG of the format's size.</summary>
    public static CheckedWrappedImage? Check(byte[] upload, WrappedCardFormat format)
    {
        if (upload.Length == 0 || upload.Length > MaxBytes)
            return null;

        using var data = SKData.CreateCopy(upload);
        using var codec = SKCodec.Create(data);
        if (codec is null || codec.EncodedFormat != SKEncodedImageFormat.Png || codec.FrameCount > 1)
            return null;

        var (width, height) = SizeOf(format);
        if (codec.Info.Width != width || codec.Info.Height != height)
            return null;

        var info = new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Premul, SKColorSpace.CreateSrgb());
        using var bitmap = new SKBitmap();
        if (!bitmap.TryAllocPixels(info) || codec.GetPixels(info, bitmap.GetPixels()) != SKCodecResult.Success)
            return null;

        using var image = SKImage.FromBitmap(bitmap);
        using var encoded = image.Encode(SKEncodedImageFormat.Png, 100);
        if (encoded is null)
            return null;

        var png = encoded.ToArray();
        if (png.Length > MaxStoredBytes)
            return null;
        return new CheckedWrappedImage(png, Convert.ToHexString(SHA256.HashData(png)).ToLowerInvariant());
    }
}
