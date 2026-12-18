using System.Net;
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

    private sealed class Answering(HttpStatusCode status, string body) : HttpMessageHandler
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
            return new HttpResponseMessage(status) { Content = new StringContent(body) };
        }
    }
}
