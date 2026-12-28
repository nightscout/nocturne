using System.IO.Compression;
using FluentAssertions;
using Nocturne.Connectors.Twiist.Utilities;
using Xunit;

namespace Nocturne.Connectors.Twiist.Tests.Utilities;

public class TwiistBlobDecoderTests
{
    private static string Blob(int length)
    {
        using var compressed = new MemoryStream();
        using (var deflate = new DeflateStream(compressed, CompressionLevel.Fastest, leaveOpen: true))
            deflate.Write(new byte[length]);
        return Convert.ToBase64String(compressed.ToArray());
    }

    [Fact]
    public void A_blob_is_decoded_up_to_the_longest_length()
    {
        TwiistBlobDecoder.ParseGlucoseRecords(Blob(TwiistBlobDecoder.MaxBytes)).Should().HaveCount(TwiistBlobDecoder.MaxBytes / 8);

        FluentActions.Invoking(() => TwiistBlobDecoder.ParseGlucoseRecords(Blob(TwiistBlobDecoder.MaxBytes + 8)))
            .Should().Throw<HttpRequestException>();
    }
}
