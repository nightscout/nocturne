using System.Security.Cryptography;
using Nocturne.API.Services.Wrapped;
using Nocturne.Core.Models.Wrapped;
using SkiaSharp;

namespace Nocturne.API.Tests.Services.Wrapped;

[Trait("Category", "Unit")]
public class WrappedLinkImagesTests
{
    private static byte[] Encode(int width, int height, SKEncodedImageFormat format = SKEncodedImageFormat.Png)
    {
        using var bitmap = new SKBitmap(width, height);
        bitmap.Erase(SKColors.CornflowerBlue);
        using var data = bitmap.Encode(format, 90);
        return data.ToArray();
    }

    [Theory]
    [InlineData(WrappedCardFormat.Card, 1080, 1350)]
    [InlineData(WrappedCardFormat.Preview, 1200, 630)]
    public void APngOfTheFormatsSizeIsReEncodedAndHashed(WrappedCardFormat format, int width, int height)
    {
        var image = WrappedLinkImages.Check(Encode(width, height), format)!;

        using var codec = SKCodec.Create(SKData.CreateCopy(image.Png));
        codec.EncodedFormat.Should().Be(SKEncodedImageFormat.Png);
        codec.Info.Width.Should().Be(width);
        codec.Info.Height.Should().Be(height);
        image.Sha256.Should().Be(Convert.ToHexString(SHA256.HashData(image.Png)).ToLowerInvariant());
    }

    [Fact]
    public void APngOfAnotherSizeIsRefused() =>
        WrappedLinkImages.Check(Encode(1200, 630), WrappedCardFormat.Card).Should().BeNull();

    [Theory]
    [InlineData(SKEncodedImageFormat.Jpeg)]
    [InlineData(SKEncodedImageFormat.Webp)]
    public void AnotherFormatOfTheRightSizeIsRefused(SKEncodedImageFormat format) =>
        WrappedLinkImages.Check(Encode(1200, 630, format), WrappedCardFormat.Preview).Should().BeNull();

    [Fact]
    public void BytesAfterTheEndOfThePngAreNotKept()
    {
        var png = Encode(1200, 630);
        var appended = "PK\u0003\u0004 a second file"u8.ToArray();

        var image = WrappedLinkImages.Check([.. png, .. appended], WrappedCardFormat.Preview)!;

        image.Png.AsSpan().IndexOf(appended).Should().Be(-1);
        image.Png[^12..].Should().Equal(png[^12..], "the stored PNG ends with its IEND chunk");
    }

    [Fact]
    public void AnUploadOverTheLimitIsRefusedBeforeItIsDecoded()
    {
        var png = Encode(1200, 630);
        var padded = new byte[WrappedLinkImages.MaxBytes + 1];
        png.CopyTo(padded, 0);

        WrappedLinkImages.Check(padded, WrappedCardFormat.Preview).Should().BeNull();
    }

    [Fact]
    public void NotAnImageIsRefused()
    {
        WrappedLinkImages.Check([], WrappedCardFormat.Card).Should().BeNull();
        WrappedLinkImages.Check("<svg xmlns=\"http://www.w3.org/2000/svg\"/>"u8.ToArray(), WrappedCardFormat.Card).Should().BeNull();
    }
}
