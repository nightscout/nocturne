using System.Net;
using System.Net.Http.Headers;
using FluentAssertions;
using Nocturne.API.Services.BackgroundServices;
using SocketIOClient.Protocol.Http;
using Xunit;
using HttpRequest = SocketIOClient.Protocol.Http.HttpRequest;

namespace Nocturne.API.Tests.Services.BackgroundServices;

[Trait("Category", "Unit")]
public class EngineIoPollingHttpClientTests
{
    [Theory]
    [InlineData(HttpStatusCode.BadRequest)]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.BadGateway)]
    public async Task SendAsync_AnswerThatIsNotASuccess_Throws(HttpStatusCode status)
    {
        using var http = new HttpClient(new Answering(status, "{\"code\":1}"));
        var client = new EngineIoPollingHttpClient(http);

        var send = () => client.SendAsync(Poll(), CancellationToken.None);

        (await send.Should().ThrowAsync<HttpRequestException>()).Which.StatusCode.Should().Be(status);
    }

    [Fact]
    public async Task SendAsync_Success_ReturnsTheBody()
    {
        using var http = new HttpClient(new Answering(HttpStatusCode.OK, "40"));
        var client = new EngineIoPollingHttpClient(http);

        var response = await client.SendAsync(Poll(), CancellationToken.None);

        (await response.ReadAsStringAsync()).Should().Be("40");
    }

    /// <summary>
    /// A parking page, a maintenance answer or a proxy's empty answer, served with a success status to
    /// a poll, is not Engine.IO: the library would poll again at once, as fast as it is answered.
    /// </summary>
    [Theory]
    [InlineData(HttpStatusCode.OK, "text/html", "<html><body>Parked</body></html>")]
    [InlineData(HttpStatusCode.OK, "application/json", "{\"status\":\"maintenance\"}")]
    [InlineData(HttpStatusCode.OK, "text/plain", "Service unavailable")]
    [InlineData(HttpStatusCode.OK, "text/plain", "")]
    [InlineData(HttpStatusCode.NoContent, null, "")]
    public async Task SendAsync_PollAnsweredWithSomethingOtherThanEngineIo_Throws(
        HttpStatusCode status, string? mediaType, string body)
    {
        using var http = new HttpClient(new Answering(status, body, mediaType));
        var client = new EngineIoPollingHttpClient(http);

        var send = () => client.SendAsync(Poll(), CancellationToken.None);

        await send.Should().ThrowAsync<HttpRequestException>();
    }

    [Theory]
    [InlineData("text/plain", "0{\"sid\":\"s\"}")]
    [InlineData("text/plain", "2")]
    [InlineData("text/plain", "bAQID")]
    [InlineData("application/octet-stream", "\u0004binary")]
    public async Task SendAsync_PollAnsweredWithPackets_ReturnsThem(string mediaType, string body)
    {
        using var http = new HttpClient(new Answering(HttpStatusCode.OK, body, mediaType));
        var client = new EngineIoPollingHttpClient(http);

        var response = await client.SendAsync(Poll(), CancellationToken.None);

        response.MediaType.Should().Be(mediaType);
        (await response.ReadAsStringAsync()).Should().Be(body);
    }

    /// <summary>Engine.IO answers a POST <c>ok</c> as <c>text/html</c>.</summary>
    [Fact]
    public async Task SendAsync_PostAnsweredOkAsHtml_Succeeds()
    {
        using var http = new HttpClient(new Answering(HttpStatusCode.OK, "ok", "text/html"));
        var client = new EngineIoPollingHttpClient(http);
        var request = Poll();
        request.Method = RequestMethod.Post;
        request.BodyText = "40";

        var response = await client.SendAsync(request, CancellationToken.None);

        (await response.ReadAsStringAsync()).Should().Be("ok");
    }

    [Fact]
    public async Task SendAsync_RequestHeaders_AreSentWithTheContentTypeOnTheBody()
    {
        var handler = new Answering(HttpStatusCode.OK, "ok");
        using var http = new HttpClient(handler);
        var client = new EngineIoPollingHttpClient(http);
        var request = Poll();
        request.Method = RequestMethod.Post;
        request.BodyType = RequestBodyType.Text;
        request.BodyText = "40";
        request.Headers["Content-Type"] = "text/plain";
        request.Headers["X-Probe"] = "yes";

        await client.SendAsync(request, CancellationToken.None);

        handler.Last!.Method.Should().Be(HttpMethod.Post);
        handler.Last.Headers.GetValues("X-Probe").Should().Equal("yes");
        handler.LastContentType.Should().Be("text/plain");
        handler.LastBody.Should().Be("40");
    }

    private static HttpRequest Poll() => new()
    {
        Uri = new Uri("http://site.example/socket.io/?EIO=4&transport=polling&sid=s"),
        BodyType = RequestBodyType.Text,
    };

    /// <param name="mediaType">The answer's media type: <c>text/plain</c> when not given, none when null.</param>
    private sealed class Answering(HttpStatusCode status, string body, string? mediaType = "text/plain") : HttpMessageHandler
    {
        public HttpRequestMessage? Last { get; private set; }

        public string? LastContentType { get; private set; }

        public string? LastBody { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Last = request;
            LastContentType = request.Content?.Headers.ContentType?.MediaType;
            LastBody = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            var content = new StringContent(body);
            content.Headers.ContentType = mediaType is null ? null : new MediaTypeHeaderValue(mediaType);
            return new HttpResponseMessage(status) { Content = content };
        }
    }
}
