using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Nocturne.API.Extensions;

namespace Nocturne.API.Tests.Extensions;

[Trait("Category", "Unit")]
public class BufferedRequestBodyExtensionsTests
{
    private const string Body = """{"notes":"café"}""";

    private static HttpRequest Request(string contentType, Encoding encoding)
    {
        var context = new DefaultHttpContext();
        context.Request.ContentType = contentType;
        context.Request.Body = new MemoryStream(encoding.GetBytes(Body));
        return context.Request;
    }

    [Theory]
    [InlineData("application/json")]
    [InlineData("text/json")]
    [InlineData("application/merge-patch+json")]
    [InlineData("application/json; charset=utf-8")]
    public async Task A_body_in_utf8_is_read_whatever_json_media_type_it_names(string contentType)
    {
        var body = await Request(contentType, Encoding.UTF8).ReadBufferedJsonAsync(CancellationToken.None);

        body.GetProperty("notes").GetString().Should().Be("café");
    }

    [Fact]
    public async Task A_body_is_read_in_the_charset_it_names()
    {
        var body = await Request("application/json; charset=utf-16", Encoding.Unicode)
            .ReadBufferedJsonAsync(CancellationToken.None);

        body.GetProperty("notes").GetString().Should().Be("café");
    }

    [Theory]
    [InlineData("text/json", "utf-8")]
    [InlineData("application/json; charset=utf-16", "utf-16")]
    public async Task A_body_already_read_is_read_again_from_its_start(string contentType, string charset)
    {
        var request = Request(contentType, Encoding.GetEncoding(charset));
        await request.Body.CopyToAsync(Stream.Null);

        await request.ReadBufferedJsonAsync(CancellationToken.None);
        var body = await request.ReadBufferedJsonAsync(CancellationToken.None);

        body.GetProperty("notes").GetString().Should().Be("café");
    }

    [Fact]
    public async Task A_body_that_is_not_json_is_refused_as_json()
    {
        var context = new DefaultHttpContext();
        context.Request.ContentType = "application/json";
        context.Request.Body = new MemoryStream("not json"u8.ToArray());

        var read = () => context.Request.ReadBufferedJsonAsync(CancellationToken.None);

        await read.Should().ThrowAsync<JsonException>();
    }
}
