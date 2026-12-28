using System.IO.Compression;
using FluentAssertions;
using Nocturne.Connectors.Core.Extensions;
using Nocturne.Connectors.Glooko.Utilities;
using Xunit;

namespace Nocturne.Connectors.Glooko.Tests.Utilities;

public class GlookoHttpHelperTests
{
    private static HttpResponseMessage Compressed(long length)
    {
        var block = new byte[1024 * 1024];
        Array.Fill(block, (byte)' ');
        using var body = new MemoryStream();
        using (var gzip = new GZipStream(body, CompressionLevel.Fastest, leaveOpen: true))
        {
            for (var left = length; left > 0; left -= block.Length)
                gzip.Write(block, 0, (int)Math.Min(left, block.Length));
        }

        return new HttpResponseMessage { Content = new ByteArrayContent(body.ToArray()) };
    }

    [Fact]
    public async Task A_body_the_client_left_compressed_is_read()
    {
        using var response = Compressed(100);

        (await GlookoHttpHelper.ReadResponseAsync(response)).Should().HaveLength(100);
    }

    [Fact]
    public async Task A_body_the_client_left_compressed_is_read_up_to_the_longest_length()
    {
        using var response = Compressed(HttpClientExtensions.DefaultMaxResponseBytes + 1);

        await FluentActions.Invoking(() => GlookoHttpHelper.ReadResponseAsync(response))
            .Should().ThrowAsync<HttpRequestException>();
    }
}
